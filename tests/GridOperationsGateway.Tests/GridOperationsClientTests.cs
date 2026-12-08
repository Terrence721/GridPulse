using System.Net;
using GridPulse.GridOperationsGateway.Contracts;

namespace GridPulse.GridOperationsGateway.Tests;

public sealed class GridOperationsClientTests
{
    [Fact]
    public async Task GetWorkOrdersAsync_ReturnsEmptyList_WhenBackendReturnsEmpty()
    {
        var handler = new FakeHttpMessageHandler(async (req, ct) =>
        {
            var json = JsonSerializer.Serialize<List<WorkOrderDto>>([]);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        });
        var factory = new FakeHttpClientFactory(new Dictionary<string, HttpMessageHandler>
        {
            ["grid-operations"] = handler
        });
        var client = new GridOperationsClient(factory);
        var result = await client.GetWorkOrdersAsync(TestContext.Current.CancellationToken);
        Assert.NotNull(result);
        Assert.Empty(result);
    }

    [Fact]
    public async Task GetWorkOrdersAsync_ReturnsWorkOrders_WhenBackendReturnsData()
    {
        var workOrders = new List<WorkOrderDto>
        {
            new WorkOrderDto
            {
                Id = Guid.NewGuid(),
                HazardType = "DownedLine",
                Description = "Test order",
                Status = "Reported",
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            }
        };
        var handler = new FakeHttpMessageHandler(async (req, ct) =>
        {
            var json = JsonSerializer.Serialize(workOrders);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        });
        var factory = new FakeHttpClientFactory(new Dictionary<string, HttpMessageHandler>
        {
            ["grid-operations"] = handler
        });
        var client = new GridOperationsClient(factory);
        var result = await client.GetWorkOrdersAsync(TestContext.Current.CancellationToken);
        Assert.NotNull(result);
        Assert.Single(result);
        Assert.Equal("DownedLine", result[0].HazardType);
    }

    [Fact]
    public async Task GetWorkOrderAsync_ReturnsNull_WhenBackendReturns404()
    {
        var handler = new FakeHttpMessageHandler(async (req, ct) =>
        {
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var factory = new FakeHttpClientFactory(new Dictionary<string, HttpMessageHandler>
        {
            ["grid-operations"] = handler
        });
        var client = new GridOperationsClient(factory);
        var result = await client.GetWorkOrderAsync(Guid.NewGuid(), TestContext.Current.CancellationToken);
        Assert.Null(result);
    }

    [Fact]
    public async Task GetWorkOrderAsync_ReturnsWorkOrder_WhenFound()
    {
        var workOrder = new WorkOrderDto
        {
            Id = Guid.NewGuid(),
            HazardType = "TreeDown",
            Description = " Fallen tree on road",
            Status = "In Progress",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        var handler = new FakeHttpMessageHandler(async (req, ct) =>
        {
            var json = JsonSerializer.Serialize(workOrder);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        });
        var factory = new FakeHttpClientFactory(new Dictionary<string, HttpMessageHandler>
        {
            ["grid-operations"] = handler
        });
        var client = new GridOperationsClient(factory);
        var result = await client.GetWorkOrderAsync(workOrder.Id, TestContext.Current.CancellationToken);
        Assert.NotNull(result);
        Assert.Equal(workOrder.Id, result!.Id);
        Assert.Equal("TreeDown", result.HazardType);
    }

    [Fact]
    public async Task GetOutagesAsync_ReturnsEmptyList_WhenBackendReturnsEmpty()
    {
        var handler = new FakeHttpMessageHandler(async (req, ct) =>
        {
            var json = JsonSerializer.Serialize<List<OutageDto>>([]);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        });
        var factory = new FakeHttpClientFactory(new Dictionary<string, HttpMessageHandler>
        {
            ["grid-operations"] = handler
        });
        var client = new GridOperationsClient(factory);
        var result = await client.GetOutagesAsync(TestContext.Current.CancellationToken);
        Assert.NotNull(result);
        Assert.Empty(result);
    }

    [Fact]
    public async Task CreateWorkOrderAsync_ReturnsCreated_WhenSuccess()
    {
        var request = new CreateWorkOrderRequest(
            HazardType: "DownedLine",
            MeterId: "M-001",
            AccountId: "A-001",
            StreetName: "Main St",
            StreetNumber: 123,
            Description: "Test description",
            AssignedCrew: null
        );
        var handler = new FakeHttpMessageHandler(async (req, ct) =>
        {
            return new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = new StringContent("{\"id\":\"test-id\"}", Encoding.UTF8, "application/json")
            };
        });
        var factory = new FakeHttpClientFactory(new Dictionary<string, HttpMessageHandler>
        {
            ["grid-operations"] = handler
        });
        var client = new GridOperationsClient(factory);
        var result = await client.CreateWorkOrderAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, result.StatusCode);
    }

    [Fact]
    public async Task UpdateStatusAsync_ReturnsOk_WhenSuccess()
    {
        var request = new UpdateWorkOrderStatusRequest(Status: "In Progress");
        var handler = new FakeHttpMessageHandler(async (req, ct) =>
        {
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"status\":\"In Progress\"}", Encoding.UTF8, "application/json")
            };
        });
        var factory = new FakeHttpClientFactory(new Dictionary<string, HttpMessageHandler>
        {
            ["grid-operations"] = handler
        });
        var client = new GridOperationsClient(factory);
        var result = await client.UpdateStatusAsync(Guid.NewGuid(), request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
    }

    [Fact]
    public async Task GetOutageAsync_ReturnsOutage_WhenBackendReturnsData()
    {
        var outage = Outage(Guid.NewGuid(), "Main St", 100, 260, "Open");
        var (client, _) = Stubbed(_ => Json(HttpStatusCode.OK, outage));

        var result = await client.GetOutageAsync(outage.Id, TestContext.Current.CancellationToken);

        // The whole DTO, not just the id and status: the range pair is what
        // WorkOrderDetailDto hands the console to place a Street View link along the street.
        Assert.NotNull(result);
        Assert.Equal(outage.Id, result.Id);
        Assert.Equal("Main St", result.StreetName);
        Assert.Equal(100, result.StreetNumberRangeStart);
        Assert.Equal(260, result.StreetNumberRangeEnd);
        Assert.Equal("Open", result.Status);
        Assert.Equal(outage.DetectedAt, result.DetectedAt);
    }

    [Fact]
    public async Task GetOutageAsync_ReturnsNull_WhenBackendReturns404()
    {
        var (client, sent) = Stubbed(_ => new HttpResponseMessage(HttpStatusCode.NotFound));

        var result = await client.GetOutageAsync(Guid.NewGuid(), TestContext.Current.CancellationToken);

        Assert.Null(result);
        Assert.Single(sent);
    }

    // The 404 branch of GetOrNullAsync (GridOperationsClient.cs:39) is a filter on the status code, not a
    // catch-all: everything else has to reach the caller as the failure it is. Swallowing a 503 as null
    // would let Program.cs:74 report "that work order does not exist" for a backend that is merely down.
    [Fact]
    public async Task GetOutageAsync_PropagatesTheFailure_WhenBackendReturns503()
    {
        var (client, _) = Stubbed(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.GetOutageAsync(Guid.NewGuid(), TestContext.Current.CancellationToken));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, exception.StatusCode);
    }

    [Fact]
    public async Task GetWorkOrderAsync_PropagatesTheFailure_WhenBackendReturns500()
    {
        var (client, _) = Stubbed(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.GetWorkOrderAsync(Guid.NewGuid(), TestContext.Current.CancellationToken));

        Assert.Equal(HttpStatusCode.InternalServerError, exception.StatusCode);
    }

    // A transport failure (nothing answered at all) has no status code to filter on, so it propagates too -
    // which is the same HttpRequestException the 404 filter reads, distinguished only by StatusCode being
    // null. Pinned separately from the 503 case because those are two different operator problems.
    [Fact]
    public async Task GetOutageAsync_PropagatesAStatuslessHttpRequestException_OnTransportFailure()
    {
        var (client, _) = Stubbed(_ => throw new HttpRequestException("GridOperations is unreachable"));

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.GetOutageAsync(Guid.NewGuid(), TestContext.Current.CancellationToken));

        Assert.Null(exception.StatusCode);
    }

    [Fact]
    public async Task GetOutagesAsync_ReturnsEveryOutage_WhenBackendReturnsData()
    {
        var open = Outage(Guid.NewGuid(), "Main St", 100, 260, "Open");
        var repairing = Outage(Guid.NewGuid(), "Oak Ave", 400, 498, "Repairing");
        var (client, _) = Stubbed(_ => Json(HttpStatusCode.OK, new List<OutageDto> { open, repairing }));

        var result = await client.GetOutagesAsync(TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.Equal(2, result.Count);
        Assert.Equal(open.Id, result[0].Id);
        Assert.Equal(repairing.Id, result[1].Id);
        Assert.Equal("Main St", result[0].StreetName);
        Assert.Equal("Oak Ave", result[1].StreetName);
        Assert.Equal("Open", result[0].Status);
        Assert.Equal("Repairing", result[1].Status);
    }

    // Request shapes, because each of these paths is GridOperations' own route table reached through the
    // "grid-operations" named client (Program.cs:24, BaseAddress http://grid-operations). A path that drifts
    // here fails against a live backend rather than in a test.
    [Theory]
    [InlineData("/work-orders")]
    [InlineData("/outages")]
    public async Task GetCollectionsAsync_RequestGetAtTheBackendRoute(string expectedPath)
    {
        var (client, sent) = Stubbed(_ => Json<WorkOrderDto[]>(HttpStatusCode.OK, Array.Empty<WorkOrderDto>()));

        if (expectedPath == "/work-orders")
        {
            await client.GetWorkOrdersAsync(TestContext.Current.CancellationToken);
        }
        else
        {
            await client.GetOutagesAsync(TestContext.Current.CancellationToken);
        }

        var request = Assert.Single(sent);
        Assert.Equal("GET", request.Method);
        Assert.Equal(expectedPath, request.Path);
        Assert.Null(request.Body);
    }

    [Theory]
    [InlineData("work-order")]
    [InlineData("outage")]
    public async Task GetByGuidAsync_RequestGetAtTheItemRoute_WithTheIdAsTheSegment(string which)
    {
        var id = Guid.NewGuid();
        var (client, sent) = Stubbed(which == "work-order"
            ? _ => Json(HttpStatusCode.OK, WorkOrder(id))
            : _ => Json(HttpStatusCode.OK, Outage(id, "Main St", 100, 260, "Open")));

        if (which == "work-order")
        {
            await client.GetWorkOrderAsync(id, TestContext.Current.CancellationToken);
        }
        else
        {
            await client.GetOutageAsync(id, TestContext.Current.CancellationToken);
        }

        var request = Assert.Single(sent);
        Assert.Equal("GET", request.Method);
        // The exact path, not "contains the id": the route is /work-orders/{id}, so anything appended or
        // dropped here would be a different endpoint.
        Assert.Equal(which == "work-order" ? $"/work-orders/{id}" : $"/outages/{id}", request.Path);
    }

    [Fact]
    public async Task CreateWorkOrderAsync_PostsTheRequestJson_ToTheCollectionRoute()
    {
        var request = new CreateWorkOrderRequest(
            HazardType: "DownedLine",
            MeterId: "M-001",
            AccountId: "A-001",
            StreetName: "Main St",
            StreetNumber: 123,
            Description: "Tree on primary conductor",
            AssignedCrew: null);
        var (client, sent) = Stubbed(_ => new HttpResponseMessage(HttpStatusCode.Created));

        var response = await client.CreateWorkOrderAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var posted = Assert.Single(sent);
        Assert.Equal("POST", posted.Method);
        Assert.Equal("/work-orders", posted.Path);

        // Body content, so a contract change (a renamed property, a dropped field) is visible: GridOperations
        // binds this payload as its own create request, and the gateway forwards it verbatim at Program.cs:79-85.
        Assert.NotNull(posted.Body);
        using var body = JsonDocument.Parse(posted.Body);
        Assert.Equal("DownedLine", body.RootElement.GetProperty("hazardType").GetString());
        Assert.Equal("M-001", body.RootElement.GetProperty("meterId").GetString());
        Assert.Equal("A-001", body.RootElement.GetProperty("accountId").GetString());
        Assert.Equal("Main St", body.RootElement.GetProperty("streetName").GetString());
        Assert.Equal(123, body.RootElement.GetProperty("streetNumber").GetInt32());
        Assert.Equal("Tree on primary conductor", body.RootElement.GetProperty("description").GetString());
        Assert.Equal(JsonValueKind.Null, body.RootElement.GetProperty("assignedCrew").ValueKind);
    }

    [Fact]
    public async Task UpdateStatusAsync_PatchesTheStatusRoute_WithTheIdAndTheNewStatus()
    {
        var id = Guid.NewGuid();
        var (client, sent) = Stubbed(_ => new HttpResponseMessage(HttpStatusCode.OK));

        var response = await client.UpdateStatusAsync(id, new UpdateWorkOrderStatusRequest("In Progress"), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var patched = Assert.Single(sent);
        Assert.Equal("PATCH", patched.Method);
        // PATCH on /{id}/status, not PUT on the order: the gateway forwards this shape to GridOperations at
        // Program.cs:86-92, and a wrong verb or path is a 404 the console would show as "order not found".
        Assert.Equal($"/work-orders/{id}/status", patched.Path);
        Assert.NotNull(patched.Body);
        using var body = JsonDocument.Parse(patched.Body);
        Assert.Equal("In Progress", body.RootElement.GetProperty("status").GetString());
    }

    private static WorkOrderDto WorkOrder(Guid id) => new()
    {
        Id = id,
        HazardType = "DownedLine",
        Description = "Tree on primary conductor",
        Status = "Open",
        CreatedAt = new DateTimeOffset(2026, 3, 14, 8, 30, 0, TimeSpan.Zero),
        UpdatedAt = new DateTimeOffset(2026, 3, 14, 8, 30, 0, TimeSpan.Zero)
    };

    // OutageDto's StreetName/range/Status/DetectedAt are required members, so a stub body that leaves them
    // out does not deserialize - GetFromJsonAsync reports the missing member rather than handing back a
    // half-filled DTO. Every stub here is a full DTO for that reason.
    private static OutageDto Outage(Guid id, string streetName, int rangeStart, int rangeEnd, string status) => new()
    {
        Id = id,
        StreetName = streetName,
        StreetNumberRangeStart = rangeStart,
        StreetNumberRangeEnd = rangeEnd,
        DetectedAt = new DateTimeOffset(2026, 3, 14, 8, 28, 0, TimeSpan.Zero),
        Status = status
    };

    private static HttpResponseMessage Json<T>(HttpStatusCode status, T body) =>
        new(status)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
        };

    /// <summary>
    /// A client whose transport records what it was asked to send before answering, so a test can assert on
    /// the request the same way it asserts on the result. The body is read here (from the stub's side) while
    /// it is still readable.
    /// </summary>
    private static (GridOperationsClient Client, List<HttpRequestSnapshot> Sent) Stubbed(Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var sent = new List<HttpRequestSnapshot>();
        var factory = new FakeHttpClientFactory(new Dictionary<string, HttpMessageHandler>
        {
            ["grid-operations"] = new FakeHttpMessageHandler(async (request, _) =>
            {
                sent.Add(new HttpRequestSnapshot(
                    request.Method.Method,
                    request.RequestUri!.AbsolutePath,
                    request.Content is null
                        ? null
                        : await request.Content.ReadAsStringAsync(cancellationToken)));

                return respond(request);
            })
        });

        return (new GridOperationsClient(factory), sent);
    }

    private sealed record HttpRequestSnapshot(string Method, string Path, string? Body);
}
