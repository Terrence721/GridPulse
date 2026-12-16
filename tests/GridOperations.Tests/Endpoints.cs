// System.Net (HttpStatusCode) and System.Net.Http.Json (PostAsJsonAsync/PatchAsJsonAsync/
// ReadFromJsonAsync) are declared as <Using Include> globals in this project's csproj;
// spelled out here as well so the file compiles on its own under an IDE language service
// that evaluates it without those project-wide globals.
using System.Net;
using System.Net.Http.Json;
using GridPulse.GridOperations;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace GridPulse.GridOperations.Tests;

// Direct HTTP tests for GridOperations' Minimal API endpoints, hosted through
// WebApplicationFactory<Program> so the real builder pipeline runs.
//
// The app's builder throws an InvalidOperationException when building the
// schema-registry client unless `services:schema-registry:http:0` is configured, and
// its startup validation gate would `return 1` before mapping endpoints if the
// Aspire-supplied settings were missing. Both are satisfied by the environment
// variables set in the static constructor. UsageAnomalyConsumer's IHostedService
// descriptor is removed so the host never tries to reach a real Kafka broker.
public sealed class GridOperationsTestWebApplicationFactory : WebApplicationFactory<Program>
{
    private const string InMemoryDatabaseName = "GridOperationsTestDb";

    // Values Aspire/the host would normally supply. Set as environment variables
    // before Build() reads configuration.
    private static readonly (string Key, string Value)[] SuppliedSettings =
    [
        ("services__schema-registry__http__0", "http://localhost:8081"),
        ("ConnectionStrings__kafka", "localhost:9092"),
        ("ASPNET" + "CORE_ENVIRONMENT", "Testing")
    ];

    static GridOperationsTestWebApplicationFactory()
    {
        foreach (var (key, value) in SuppliedSettings)
        {
            Environment.SetEnvironmentVariable(key, value);
        }
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureTestServices(services =>
        {
            // Replace the real (Npgsql) DbContext with an EF InMemory database so the
            // startup Migrate() call is a no-op and no Postgres is required.
            //
            // Aspire's AddNpgsqlDbContext registers the context the same way AddDbContextPool
            // does, but attaches its UseNpgsql call (and the eager connection-string check it
            // performs) to an IDbContextOptionsConfiguration<TContext> descriptor - a service
            // type distinct from DbContextOptions<TContext>. EF's options factory applies
            // every registered configuration to the same builder, so leaving that descriptor
            // in place while AddDbContext adds a UseInMemoryDatabase one makes EF see two
            // providers ("only a single database provider can be registered"). All three
            // Npgsql-side descriptors therefore have to go before the InMemory context is
            // registered; with UseNpgsql gone the connection string is never resolved.
            var aspireDescriptors = services.Where(d =>
                    d.ServiceType == typeof(DbContextOptions<GridOperationsDbContext>)
                    || d.ServiceType == typeof(IDbContextOptionsConfiguration<GridOperationsDbContext>)
                    || d.ServiceType == typeof(GridOperationsDbContext))
                .ToList();
            foreach (var descriptor in aspireDescriptors)
            {
                services.Remove(descriptor);
            }

            services.AddDbContext<GridOperationsDbContext>(options =>
                options.UseInMemoryDatabase(InMemoryDatabaseName));

            // The Kafka consumer would try to reach a real broker; the endpoints under
            // test never depend on it, so drop the hosted-service descriptor.
            var consumerDescriptor = services.FirstOrDefault(d =>
                d.ImplementationType == typeof(UsageAnomalyConsumer));
            if (consumerDescriptor is not null)
            {
                services.Remove(consumerDescriptor);
            }
        });
    }
}

public class GridOperationsEndpointsTests : IClassFixture<GridOperationsTestWebApplicationFactory>
{
    private readonly GridOperationsTestWebApplicationFactory _factory;

    public GridOperationsEndpointsTests(GridOperationsTestWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task Post_WorkOrders_ValidHazardType_CreatesAndReturnsCreated()
    {
        var client = _factory.CreateClient();
        var request = new CreateWorkOrderRequest("DownedWire", "MTR-100-Main", "ACC-1", "Main St", 100, "Line down", "Crew1");

        var response = await client.PostAsJsonAsync("/work-orders", request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var created = await response.Content.ReadFromJsonAsync<WorkOrder>(TestContext.Current.CancellationToken);
        Assert.NotNull(created);
        Assert.NotEqual(Guid.Empty, created!.Id);
        Assert.Equal("Reported", created.Status);
        Assert.Equal("DownedWire", created.HazardType);
        Assert.Equal(100, created.StreetNumber);
        Assert.Equal("Crew1", created.AssignedCrew);
    }

    [Fact]
    public async Task Post_WorkOrders_UnknownCrew_ReturnsBadRequest()
    {
        var client = _factory.CreateClient();
        // A crew outside the fixed roster (or a legacy free-text value) is rejected even
        // though the hazard type is valid, so the API enforces the closed set.
        var request = new CreateWorkOrderRequest("DownedWire", null, null, null, null, "Line down", "Crew A");

        var response = await client.PostAsJsonAsync("/work-orders", request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("Crew A", body);
    }

    [Fact]
    public async Task Post_WorkOrders_UnknownHazardType_ReturnsBadRequest()
    {
        var client = _factory.CreateClient();
        var request = new CreateWorkOrderRequest("DownedLine", null, null, null, null, "Invalid hazard type", null);

        var response = await client.PostAsJsonAsync("/work-orders", request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("DownedLine", body);
    }

    [Fact]
    public async Task Get_WorkOrders_ContainsCreatedWorkOrder()
    {
        var client = _factory.CreateClient();
        var createResponse = await client.PostAsJsonAsync("/work-orders",
            new CreateWorkOrderRequest("BlownTransformer", null, null, "Main St", 105, "Transformer blew", null),
            TestContext.Current.CancellationToken);
        var created = await createResponse.Content.ReadFromJsonAsync<WorkOrder>(TestContext.Current.CancellationToken);

        var response = await client.GetAsync("/work-orders", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var workOrders = await response.Content.ReadFromJsonAsync<List<WorkOrder>>(TestContext.Current.CancellationToken);
        Assert.NotNull(workOrders);
        // Other tests in this process share the fixed-name InMemory database, so
        // assert membership, not an exact count.
        Assert.Contains(created!.Id, workOrders!.Select(o => o.Id));
    }

    [Fact]
    public async Task Get_WorkOrderById_ReturnsWorkOrder()
    {
        var client = _factory.CreateClient();
        var createResponse = await client.PostAsJsonAsync("/work-orders",
            new CreateWorkOrderRequest("WeatherDamage", null, null, "Main St", 110, "Storm damage", null),
            TestContext.Current.CancellationToken);
        var created = await createResponse.Content.ReadFromJsonAsync<WorkOrder>(TestContext.Current.CancellationToken);

        var response = await client.GetAsync($"/work-orders/{created!.Id}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var workOrder = await response.Content.ReadFromJsonAsync<WorkOrder>(TestContext.Current.CancellationToken);
        Assert.NotNull(workOrder);
        Assert.Equal(created.Id, workOrder!.Id);
    }

    [Fact]
    public async Task Get_WorkOrderById_UnknownId_ReturnsNotFound()
    {
        var client = _factory.CreateClient();

        var response = await client.GetAsync($"/work-orders/{Guid.NewGuid()}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Patch_WorkOrderStatus_ValidTransition_ReturnsOkWithUpdatedStatus()
    {
        var client = _factory.CreateClient();
        var created = await (await client.PostAsJsonAsync("/work-orders",
            new CreateWorkOrderRequest("DownedWire", null, null, "Main St", 112, "Line down", "Crew2"),
            TestContext.Current.CancellationToken))
            .Content.ReadFromJsonAsync<WorkOrder>(TestContext.Current.CancellationToken);

        var response = await client.PatchAsJsonAsync(
            $"/work-orders/{created!.Id}/status",
            new UpdateWorkOrderStatusRequest("Dispatched"),
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var updated = await response.Content.ReadFromJsonAsync<WorkOrder>(TestContext.Current.CancellationToken);
        Assert.NotNull(updated);
        Assert.Equal("Dispatched", updated!.Status);
    }

    [Fact]
    public async Task Patch_WorkOrderStatus_InvalidTransition_ReturnsBadRequest()
    {
        var client = _factory.CreateClient();
        var created = await (await client.PostAsJsonAsync("/work-orders",
            new CreateWorkOrderRequest("DownedWire", null, null, "Main St", 114, "Line down", null),
            TestContext.Current.CancellationToken))
            .Content.ReadFromJsonAsync<WorkOrder>(TestContext.Current.CancellationToken);

        // "Reported" may only move to "Dispatched" or "Ignored"; skipping straight to
        // "Repaired" is not a legal transition, so the endpoint answers 400.
        var response = await client.PatchAsJsonAsync(
            $"/work-orders/{created!.Id}/status",
            new UpdateWorkOrderStatusRequest("Repaired"),
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("Cannot transition", body);
    }

    [Fact]
    public async Task Patch_WorkOrderStatus_UnknownId_ReturnsNotFound()
    {
        var client = _factory.CreateClient();

        var response = await client.PatchAsJsonAsync(
            $"/work-orders/{Guid.NewGuid()}/status",
            new UpdateWorkOrderStatusRequest("Dispatched"),
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Post_WorkOrderSession_Start_StampSurvivesAGet()
    {
        var client = _factory.CreateClient();
        var created = await (await client.PostAsJsonAsync("/work-orders",
            new CreateWorkOrderRequest("DownedWire", null, null, "Main St", 116, "Line down", "Crew4"),
            TestContext.Current.CancellationToken))
            .Content.ReadFromJsonAsync<WorkOrder>(TestContext.Current.CancellationToken);

        var response = await client.PostAsJsonAsync(
            $"/work-orders/{created!.Id}/session",
            new SetWorkOrderSessionRequest("start"),
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var session = await response.Content.ReadFromJsonAsync<WorkOrder>(TestContext.Current.CancellationToken);
        Assert.NotNull(session!.CrewStartedAt);
        Assert.Null(session.CrewStoppedAt);

        // The point of the route: the stamp is committed, so a later GET - what the console
        // refetches after the mutation - shows the session, not just this response.
        var refetched = await (await client.GetAsync($"/work-orders/{created.Id}", TestContext.Current.CancellationToken))
            .Content.ReadFromJsonAsync<WorkOrder>(TestContext.Current.CancellationToken);
        Assert.Equal(session.CrewStartedAt, refetched!.CrewStartedAt);
    }

    [Fact]
    public async Task Post_WorkOrderSession_Stop_AfterStart_RecordsBothEnds()
    {
        var client = _factory.CreateClient();
        var createResponse = await client.PostAsJsonAsync("/work-orders",
            new CreateWorkOrderRequest(WorkOrderHazardTypes.VegetationContact, null, null, "Main St", 118, "Tree on line", "Crew5"),
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);
        var created = await createResponse.Content.ReadFromJsonAsync<WorkOrder>(TestContext.Current.CancellationToken);

        var startResponse = await client.PostAsJsonAsync($"/work-orders/{created!.Id}/session",
            new SetWorkOrderSessionRequest("start"), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, startResponse.StatusCode);
        var started = await startResponse.Content.ReadFromJsonAsync<WorkOrder>(TestContext.Current.CancellationToken);
        Assert.NotNull(started!.CrewStartedAt);

        var stopResponse = await client.PostAsJsonAsync(
            $"/work-orders/{created.Id}/session",
            new SetWorkOrderSessionRequest("stop"),
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, stopResponse.StatusCode);
        var stopped = await stopResponse.Content.ReadFromJsonAsync<WorkOrder>(TestContext.Current.CancellationToken);

        Assert.Equal(started.CrewStartedAt, stopped!.CrewStartedAt);
        Assert.NotNull(stopped.CrewStoppedAt);
        Assert.True(stopped.CrewStoppedAt >= stopped.CrewStartedAt);
    }

    [Fact]
    public async Task Post_WorkOrderSession_Start_Twice_KeepsOriginalStartTime()
    {
        var client = _factory.CreateClient();
        var created = await (await client.PostAsJsonAsync("/work-orders",
            new CreateWorkOrderRequest("DownedWire", null, null, "Main St", 120, "Line down", "Crew6"),
            TestContext.Current.CancellationToken))
            .Content.ReadFromJsonAsync<WorkOrder>(TestContext.Current.CancellationToken);

        var first = await (await client.PostAsJsonAsync($"/work-orders/{created!.Id}/session",
            new SetWorkOrderSessionRequest("start"), TestContext.Current.CancellationToken))
            .Content.ReadFromJsonAsync<WorkOrder>(TestContext.Current.CancellationToken);
        var second = await (await client.PostAsJsonAsync($"/work-orders/{created.Id}/session",
            new SetWorkOrderSessionRequest("start"), TestContext.Current.CancellationToken))
            .Content.ReadFromJsonAsync<WorkOrder>(TestContext.Current.CancellationToken);

        // A dispatcher double-clicking Start must not slide the start time forward and
        // shrink the duration the expanded row reports.
        Assert.Equal(first!.CrewStartedAt, second!.CrewStartedAt);
    }

    [Fact]
    public async Task Post_WorkOrderSession_UnknownAction_ReturnsBadRequest()
    {
        var client = _factory.CreateClient();
        var created = await (await client.PostAsJsonAsync("/work-orders",
            new CreateWorkOrderRequest("DownedWire", null, null, "Main St", 122, "Line down", "Crew7"),
            TestContext.Current.CancellationToken))
            .Content.ReadFromJsonAsync<WorkOrder>(TestContext.Current.CancellationToken);

        var response = await client.PostAsJsonAsync(
            $"/work-orders/{created!.Id}/session",
            new SetWorkOrderSessionRequest("pause"),
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("pause", body);
    }

    [Fact]
    public async Task Post_WorkOrderSession_UnknownId_ReturnsNotFound()
    {
        var client = _factory.CreateClient();

        var response = await client.PostAsJsonAsync(
            $"/work-orders/{Guid.NewGuid()}/session",
            new SetWorkOrderSessionRequest("start"),
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Get_Outages_ContainsSeededOutage()
    {
        // POST /work-orders creates no Outage rows (the OutageCorrelator/Kafka path
        // would), so seed one directly to give GET /outages something to return.
        var outage = new Outage
        {
            Id = Guid.NewGuid(),
            StreetName = "Main St",
            StreetNumberRangeStart = 100,
            StreetNumberRangeEnd = 110,
            DetectedAt = DateTimeOffset.UtcNow
        };
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<GridOperationsDbContext>();
            db.Outages.Add(outage);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var client = _factory.CreateClient();
        var response = await client.GetAsync("/outages", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var outages = await response.Content.ReadFromJsonAsync<List<Outage>>(TestContext.Current.CancellationToken);
        Assert.NotNull(outages);
        Assert.Contains(outage.Id, outages!.Select(o => o.Id));
    }

    [Fact]
    public async Task Get_OutageById_ReturnsOutage()
    {
        var outage = new Outage
        {
            Id = Guid.NewGuid(),
            StreetName = "Oak St",
            StreetNumberRangeStart = 200,
            StreetNumberRangeEnd = 210,
            DetectedAt = DateTimeOffset.UtcNow
        };
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<GridOperationsDbContext>();
            db.Outages.Add(outage);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var client = _factory.CreateClient();
        var response = await client.GetAsync($"/outages/{outage.Id}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var fetched = await response.Content.ReadFromJsonAsync<Outage>(TestContext.Current.CancellationToken);
        Assert.NotNull(fetched);
        Assert.Equal(outage.Id, fetched!.Id);
        Assert.Equal("Suspected", fetched.Status);
    }

    [Fact]
    public async Task Get_OutageById_UnknownId_ReturnsNotFound()
    {
        var client = _factory.CreateClient();

        var response = await client.GetAsync($"/outages/{Guid.NewGuid()}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}
