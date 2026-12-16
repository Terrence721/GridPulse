using Confluent.Kafka;
using Confluent.Kafka.SyncOverAsync;
using Confluent.SchemaRegistry;
using Confluent.SchemaRegistry.Serdes;
using GridPulse.GridOperations;
using GridPulse.GridOperations.Avro;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults();
builder.AddNpgsqlDbContext<GridOperationsDbContext>("gridoperationsdb", settings => settings.DisableHealthChecks = true);

builder.AddValidatedOptions<GridOperationsOptions>(GridOperationsOptions.SectionName);

// All WorkOrderSeedOptions fields are optional, so ValidateOnStart passes with an empty
// (absent) section and the seeder simply no-ops - test hosts need no factory change.
builder.AddValidatedOptions<WorkOrderSeedOptions>(WorkOrderSeedOptions.SectionName);

builder.Services.AddSingleton<WorkOrderStatusTransitioner>();
builder.Services.AddSingleton<OutageCorrelator>();
builder.Services.AddScoped<WorkOrderStatusUpdater>();
builder.Services.AddScoped<WorkOrderCorrelationProcessor>();
builder.Services.AddScoped<WorkOrderSeeder>();

builder.Services.AddHttpClient("account-customer", client =>
{
    client.BaseAddress = new Uri("http://account-customer");
})
// account-customer's /meters now requires a bearer token. The handler mints and caches the
// grid-ops-m2m client-credentials token from Identity and attaches it to every outgoing
// request. When M2MClient:Secret (or the injected Identity endpoint) is absent - the test
// hosts and standalone launches - it is a pure pass-through and nothing changes.
.ConfigurePrimaryHttpMessageHandler(() => new M2MClientCredentialsHandler(
    authority: builder.Configuration["services:identity:https:0"] ?? builder.Configuration["services:identity:http:0"],
    clientId: "grid-ops-m2m",
    clientSecret: builder.Configuration["M2MClient:Secret"]));

builder.Services.AddSingleton<ISchemaRegistryClient>(_ =>
{
    var schemaRegistryUrl = builder.Configuration["services:schema-registry:http:0"]
        ?? throw new InvalidOperationException("Schema registry endpoint not configured.");
    return new CachedSchemaRegistryClient(new SchemaRegistryConfig { Url = schemaRegistryUrl });
});

// Latest, not Earliest - a replayed historical anomaly for a meter that has since resumed
// transmitting would spawn a stale draft WorkOrder with nothing to ever resolve it, since
// there's no corresponding "meter came back online" event on this topic. Same reasoning as
// InvoicePaymentConsumer's AutoOffsetReset.Latest in Billing.
builder.AddKafkaConsumer<string, UsageAnomalyDetected>("kafka", settings =>
{
    settings.Config.GroupId = "grid-operations";
    settings.Config.AutoOffsetReset = AutoOffsetReset.Latest;
    settings.DisableHealthChecks = true;
}, (sp, consumerBuilder) =>
{
    var schemaRegistry = sp.GetRequiredService<ISchemaRegistryClient>();
    consumerBuilder.SetValueDeserializer(new AvroDeserializer<UsageAnomalyDetected>(schemaRegistry).AsSyncOverAsync());
});
// Raw-byte dead-letter producer for UsageAnomalyConsumer's poison-pill handling.
builder.AddGridPulseDeadLetterProducer();
builder.Services.AddHostedService<UsageAnomalyConsumer>();

var app = builder.Build();

if (app.Environment.IsProduction())
{
    app.UseHttpsRedirection();
    app.UseHsts();
}

app.MapDefaultEndpoints();

if (!app.Services.TryValidateStartupOptions<GridOperationsOptions>())
{
    return 1;
}

using (var scope = app.Services.CreateScope())
{
    var dbContext = scope.ServiceProvider.GetRequiredService<GridOperationsDbContext>();
    // Migrate() is relational-only; test hosts swap the provider to EF InMemory
    // (no migrations), so guard on the provider before calling it.
    if (dbContext.Database.IsRelational())
    {
        dbContext.Database.Migrate();
    }

    // A development convenience: when the host supplies WorkOrderSeed options (the AppHost
    // does, pointing at the demo city block), leave one geocodable work order behind so the
    // console's map button always has a row to drive. Disabled hosts, including the test
    // hosts, get an immediate no-op.
    await scope.ServiceProvider.GetRequiredService<WorkOrderSeeder>().SeedAsync(CancellationToken.None);
}

app.MapPost("/work-orders", async (CreateWorkOrderRequest request, GridOperationsDbContext db, CancellationToken cancellationToken) =>
{
    if (!WorkOrderHazardTypes.All.Contains(request.HazardType))
    {
        return Results.BadRequest($"Unknown HazardType '{request.HazardType}'. Valid values: {string.Join(", ", WorkOrderHazardTypes.All)}.");
    }

    // A work order can be created unassigned; but when a crew is named it must come
    // from the fixed roster so downstream filtering and the expanded-row crew view
    // can rely on a closed set of values.
    if (request.AssignedCrew is not null && !WorkOrderCrews.All.Contains(request.AssignedCrew))
    {
        return Results.BadRequest($"Unknown AssignedCrew '{request.AssignedCrew}'. Valid values: {string.Join(", ", WorkOrderCrews.All)}.");
    }

    var workOrder = new WorkOrder
    {
        Id = Guid.NewGuid(),
        HazardType = request.HazardType,
        MeterId = request.MeterId,
        AccountId = request.AccountId,
        StreetName = request.StreetName,
        StreetNumber = request.StreetNumber,
        Description = request.Description,
        AssignedCrew = request.AssignedCrew,
        Status = "Reported",
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow
    };

    db.WorkOrders.Add(workOrder);
    await db.SaveChangesAsync(cancellationToken);
    return Results.Created($"/work-orders/{workOrder.Id}", workOrder);
});

app.MapGet("/work-orders", async (GridOperationsDbContext db, CancellationToken cancellationToken) =>
    await db.WorkOrders.ToListAsync(cancellationToken));

app.MapGet("/work-orders/{id:guid}", async (Guid id, GridOperationsDbContext db, CancellationToken cancellationToken) =>
    await db.WorkOrders.FindAsync([id], cancellationToken) is { } workOrder ? Results.Ok(workOrder) : Results.NotFound());

app.MapPatch("/work-orders/{id:guid}/status", async (Guid id, UpdateWorkOrderStatusRequest request, GridOperationsDbContext db, WorkOrderStatusUpdater updater, CancellationToken cancellationToken) =>
{
    var workOrder = await db.WorkOrders.FindAsync([id], cancellationToken);
    if (workOrder is null)
    {
        return Results.NotFound();
    }

    var updated = await updater.UpdateStatusAsync(workOrder, request.Status, cancellationToken);
    return updated ? Results.Ok(workOrder) : Results.BadRequest($"Cannot transition from '{workOrder.Status}' to '{request.Status}'.");
});

// The gateway forwards POST /api/work-orders/{id}/session here; without this route every
// console Start/Stop click came back as a 404 and the crew timestamps stayed null.
app.MapPost("/work-orders/{id:guid}/session", async (Guid id, SetWorkOrderSessionRequest request, GridOperationsDbContext db, WorkOrderStatusUpdater updater, CancellationToken cancellationToken) =>
{
    var workOrder = await db.WorkOrders.FindAsync([id], cancellationToken);
    if (workOrder is null)
    {
        return Results.NotFound();
    }

    var recorded = await updater.SetSessionAsync(workOrder, request.Action, cancellationToken);
    return recorded
        ? Results.Ok(workOrder)
        : Results.BadRequest($"Unknown session action '{request.Action}'. Valid values: start, stop.");
});

app.MapGet("/outages", async (GridOperationsDbContext db, CancellationToken cancellationToken) =>
    await db.Outages.ToListAsync(cancellationToken));

app.MapGet("/outages/{id:guid}", async (Guid id, GridOperationsDbContext db, CancellationToken cancellationToken) =>
    await db.Outages.FindAsync([id], cancellationToken) is { } outage ? Results.Ok(outage) : Results.NotFound());

app.Run();
return 0;

// Required so WebApplicationFactory<Program> can host the app in tests: top-level statements
// only generate an internal Program class, which the test project cannot reference without this.
public partial class Program;
