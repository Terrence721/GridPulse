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
}
