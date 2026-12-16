using Confluent.Kafka;
using Confluent.Kafka.SyncOverAsync;
using Confluent.SchemaRegistry;
using Confluent.SchemaRegistry.Serdes;
using GridPulse.UsageAggregation;
using GridPulse.UsageAggregation.Avro;
using GridPulse.UsageAggregation.Espi;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults();
builder.AddNpgsqlDbContext<UsageAggregationDbContext>("gridpulsedb", settings => settings.DisableHealthChecks = true);
builder.Services.AddScoped<ReadingProcessor>();
builder.Services.AddScoped<UsageAnomalyProcessor>();

builder.AddValidatedOptions<UsageAnomalyOptions>(UsageAnomalyOptions.SectionName);

builder.Services.AddSingleton<ISchemaRegistryClient>(_ =>
{
    var schemaRegistryUrl = builder.Configuration["services:schema-registry:http:0"]
        ?? throw new InvalidOperationException("Schema registry endpoint not configured.");
    return new CachedSchemaRegistryClient(new SchemaRegistryConfig { Url = schemaRegistryUrl });
});

builder.AddKafkaConsumer<string, MeterReadingRaw>("kafka", settings =>
{
    settings.Config.GroupId = "usage-aggregation";
    settings.Config.AutoOffsetReset = AutoOffsetReset.Earliest;
    settings.DisableHealthChecks = true;
}, (sp, consumerBuilder) =>
{
    var schemaRegistry = sp.GetRequiredService<ISchemaRegistryClient>();
    consumerBuilder.SetValueDeserializer(new AvroDeserializer<MeterReadingRaw>(schemaRegistry).AsSyncOverAsync());
});

builder.AddKafkaProducer<string, UsageAggregated>("kafka", settings => settings.DisableHealthChecks = true, (sp, producerBuilder) =>
{
    var schemaRegistry = sp.GetRequiredService<ISchemaRegistryClient>();
    producerBuilder.SetValueSerializer(new AvroSerializer<UsageAggregated>(schemaRegistry).AsSyncOverAsync());
});
builder.Services.AddSingleton<IUsageAggregatedPublisher, UsageAggregatedPublisher>();

builder.AddKafkaProducer<string, UsageAnomalyDetected>("kafka", settings => settings.DisableHealthChecks = true, (sp, producerBuilder) =>
{
    var schemaRegistry = sp.GetRequiredService<ISchemaRegistryClient>();
    producerBuilder.SetValueSerializer(new AvroSerializer<UsageAnomalyDetected>(schemaRegistry).AsSyncOverAsync());
});
builder.Services.AddSingleton<IUsageAnomalyPublisher, UsageAnomalyPublisher>();

// Raw-byte dead-letter producer for MeterReadingConsumer's poison-pill handling.
builder.AddGridPulseDeadLetterProducer();

builder.Services.AddHostedService<MeterReadingConsumer>();
builder.Services.AddHostedService<UsageAnomalyDetector>();
// JWT validation for the ESPI endpoints. Tolerant on purpose: a launch without an
// injected Identity endpoint still builds, and its protected endpoints fail closed
// with 401.
builder.AddApiAuthentication(audience: "grid-ops-api");

var app = builder.Build();

if (app.Environment.IsProduction())
{
    app.UseHttpsRedirection();
    app.UseHsts();
}

app.UseAuthentication();
app.UseAuthorization();
app.MapDefaultEndpoints();

if (!app.Services.TryValidateStartupOptions<UsageAnomalyOptions>())
{
    return 1;
}

using (var scope = app.Services.CreateScope())
{
    var dbContext = scope.ServiceProvider.GetRequiredService<UsageAggregationDbContext>();
    // Migrate() is relational-only; test hosts swap the provider to EF InMemory
    // (no migrations), so guard on the provider before calling it.
    if (dbContext.Database.IsRelational())
    {
        dbContext.Database.Migrate();
    }
}

// The ESPI endpoints are protected by RequireAuthorization(): a valid bearer token (the
// gateway's tokens, or the grid-ops-m2m client-credentials token) is required. The auth
// middleware above is what turns a missing token into a 401.
var espis = app.MapGroup(EspiConstants.RoutePrefix).RequireAuthorization();

// JSON usage-series endpoints for charts (Phase 4b): protected by the same auth middleware.
var usage = app.MapGroup("/api/usage").RequireAuthorization();

espis.MapGet("/UsagePoint", async (UsageAggregationDbContext db, HttpRequest request) =>
{
    var accountIds = await db.HourlyUsages.Where(u => u.AccountId != "").Select(u => u.AccountId).Distinct().ToListAsync();
    var baseUrl = $"{request.Scheme}://{request.Host}";
    var xml = EspiFeedBuilder.ToXmlString(EspiFeedBuilder.BuildUsagePointCollectionFeed(baseUrl, accountIds, DateTimeOffset.UtcNow));
    return Results.Text(xml, EspiConstants.AtomContentType);
});

espis.MapGet("/UsagePoint/{accountId}", async (string accountId, UsageAggregationDbContext db, HttpRequest request) =>
{
    if (!await db.HourlyUsages.AnyAsync(u => u.AccountId == accountId)) { return Results.NotFound(); }
    var baseUrl = $"{request.Scheme}://{request.Host}";
    var xml = EspiFeedBuilder.ToXmlString(EspiFeedBuilder.BuildUsagePointFeed(baseUrl, accountId, DateTimeOffset.UtcNow));
    return Results.Text(xml, EspiConstants.AtomContentType);
});

espis.MapGet("/UsagePoint/{accountId}/MeterReading", async (string accountId, UsageAggregationDbContext db, HttpRequest request) =>
{
    if (!await db.HourlyUsages.AnyAsync(u => u.AccountId == accountId)) { return Results.NotFound(); }
    var baseUrl = $"{request.Scheme}://{request.Host}";
    var xml = EspiFeedBuilder.ToXmlString(EspiFeedBuilder.BuildMeterReadingFeed(baseUrl, accountId, DateTimeOffset.UtcNow));
    return Results.Text(xml, EspiConstants.AtomContentType);
});

espis.MapGet("/UsagePoint/{accountId}/MeterReading/{meterReadingId}/ReadingType", async (string accountId, string meterReadingId, UsageAggregationDbContext db, HttpRequest request) =>
{
    if (meterReadingId != EspiConstants.MeterReadingId) { return Results.NotFound(); }
    if (!await db.HourlyUsages.AnyAsync(u => u.AccountId == accountId)) { return Results.NotFound(); }
    var baseUrl = $"{request.Scheme}://{request.Host}";
    var xml = EspiFeedBuilder.ToXmlString(EspiFeedBuilder.BuildReadingTypeFeed(baseUrl, accountId, DateTimeOffset.UtcNow));
    return Results.Text(xml, EspiConstants.AtomContentType);
});

espis.MapGet("/UsagePoint/{accountId}/MeterReading/{meterReadingId}/IntervalBlock", async (
    string accountId,
    string meterReadingId,
    [FromQuery(Name = "published-min")] long? publishedMin,
    [FromQuery(Name = "published-max")] long? publishedMax,
    UsageAggregationDbContext db,
    HttpRequest request) =>
{
    if (meterReadingId != EspiConstants.MeterReadingId) { return Results.NotFound(); }
    if (!await db.HourlyUsages.AnyAsync(u => u.AccountId == accountId)) { return Results.NotFound(); }

    var query = db.HourlyUsages.Where(u => u.AccountId == accountId);
    if (publishedMin is not null)
    {
        var min = DateTimeOffset.FromUnixTimeSeconds(publishedMin.Value);
        query = query.Where(u => u.PeriodStart >= min);
    }
    if (publishedMax is not null)
    {
        var max = DateTimeOffset.FromUnixTimeSeconds(publishedMax.Value);
        query = query.Where(u => u.PeriodStart <= max);
    }

    var readings = await query.OrderBy(u => u.PeriodStart).ToListAsync();
    var baseUrl = $"{request.Scheme}://{request.Host}";
    var xml = EspiFeedBuilder.ToXmlString(EspiFeedBuilder.BuildIntervalBlockFeed(baseUrl, accountId, readings, DateTimeOffset.UtcNow));
    return Results.Text(xml, EspiConstants.AtomContentType);
});

// JSON usage-series endpoints for charts (Phase 4b): GET /api/usage/{accountId} with optional
// from/to window, returning kWh series data from HourlyUsages.
usage.MapGet("/{accountId}", async (string accountId, UsageAggregationDbContext db, HttpRequest request) =>
{
    var from = request.Query["from"].FirstOrDefault();
    var to = request.Query["to"].FirstOrDefault();

    var query = db.HourlyUsages.Where(u => u.AccountId == accountId);
    if (from is not null)
    {
        query = query.Where(u => u.PeriodStart >= DateTimeOffset.Parse(from));
    }
    if (to is not null)
    {
        query = query.Where(u => u.PeriodStart <= DateTimeOffset.Parse(to));
    }

    var readings = await query.OrderBy(u => u.PeriodStart).ToListAsync();
    return Results.Ok(readings.Select(r => new
    {
        AccountId = accountId,
        PeriodStart = r.PeriodStart,
        PeriodEnd = r.PeriodEnd,
        TotalKwh = r.TotalKwh
    }));
});

usage.MapGet("/{accountId}/summary", async (string accountId, UsageAggregationDbContext db) =>
{
    var count = await db.HourlyUsages.CountAsync(u => u.AccountId == accountId);
    var totalKwh = await db.HourlyUsages.Where(u => u.AccountId == accountId).SumAsync(u => u.TotalKwh);
    return Results.Ok(new { AccountId = accountId, ReadingCount = count, TotalKwh = totalKwh });
});

app.Run();
return 0;

// Required so WebApplicationFactory<Program> can host the app in tests: top-level statements
// only generate an internal Program class, which the test project cannot reference without this.
public partial class Program;
