using System.Net;
using GridPulse.UsageAggregation;
using GridPulse.UsageAggregation.Espi;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace GridPulse.UsageAggregation.Tests;

// Direct HTTP tests for UsageAggregation's ESPI (Atom/XML) GET endpoints, hosted
// through WebApplicationFactory<Program> so the real builder pipeline runs.
//
// The app's builder throws when building the schema-registry client unless
// `services:schema-registry:http:0` is configured; the static constructor supplies it
// (plus a dummy Kafka broker address) so no real infrastructure is required.
// MeterReadingConsumer and UsageAnomalyDetector are IHostedServices that would start
// against a real Kafka broker, so their descriptors are removed from the test host.
public sealed class UsageAggregationTestWebApplicationFactory : WebApplicationFactory<Program>
{
    private const string InMemoryDatabaseName = "UsageAggregationTestDb";
    internal const string SeededAccountId = "espi-acc-1";

    private static readonly (string Key, string Value)[] SuppliedSettings =
    [
        ("services__schema-registry__http__0", "http://localhost:8081"),
        ("ConnectionStrings__kafka", "localhost:9092"),
        ("ASPNET" + "CORE_ENVIRONMENT", "Testing")
    ];

    static UsageAggregationTestWebApplicationFactory()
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
                    d.ServiceType == typeof(DbContextOptions<UsageAggregationDbContext>)
                    || d.ServiceType == typeof(IDbContextOptionsConfiguration<UsageAggregationDbContext>)
                    || d.ServiceType == typeof(UsageAggregationDbContext))
                .ToList();
            foreach (var descriptor in aspireDescriptors)
            {
                services.Remove(descriptor);
            }

            services.AddDbContext<UsageAggregationDbContext>(options =>
                options.UseInMemoryDatabase(InMemoryDatabaseName));

            // The Kafka consumer and anomaly detector would try to reach a real broker;
            // the endpoints under test never depend on them, so drop both descriptors.
            var consumerDescriptor = services.FirstOrDefault(d => d.ImplementationType == typeof(MeterReadingConsumer));
            if (consumerDescriptor is not null)
            {
                services.Remove(consumerDescriptor);
            }

            var detectorDescriptor = services.FirstOrDefault(d => d.ImplementationType == typeof(UsageAnomalyDetector));
            if (detectorDescriptor is not null)
            {
                services.Remove(detectorDescriptor);
            }
        });
    }

    // The endpoints read HourlyUsages straight from the database, so give them one
    // row to report on. The InMemory database is shared process-wide, which is fine
    // here: every test asserts "contains" rather than exact counts. Each call adds
    // its own row, so repeated seeding across tests only ever grows the set.
    public void SeedHourlyUsage()
    {
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UsageAggregationDbContext>();
        var now = DateTimeOffset.UtcNow;
        db.HourlyUsages.Add(new HourlyUsage
        {
            Id = Guid.NewGuid(),
            AccountId = SeededAccountId,
            PeriodStart = now,
            PeriodEnd = now.AddHours(1),
            TotalKwh = 4.5
        });
        db.SaveChanges();
    }
}

public class UsageAggregationEndpointsTests : IClassFixture<UsageAggregationTestWebApplicationFactory>
{
    private readonly UsageAggregationTestWebApplicationFactory _factory;

    public UsageAggregationEndpointsTests(UsageAggregationTestWebApplicationFactory factory)
    {
        _factory = factory;
        // Each test gets a fresh row, so the shared account id is always known to
        // the endpoints under test regardless of InMemory database state.
        factory.SeedHourlyUsage();
    }

    [Fact]
    public async Task Get_UsagePointCollection_ReturnsAtomFeedListingSeededAccount()
    {
        var client = _factory.CreateClient();

        var response = await client.GetAsync("/espi/1_1/resource/UsagePoint", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var contentType = response.Content.Headers.ContentType!;
        // The Content-Type header carries the media type only (charset stripped by
        // HttpRequestHeaders), so assert the media type rather than the full header.
        Assert.Equal("application/atom+xml", contentType.MediaType);

        var xml = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        // The feed's id and entry titles carry the lowercase "usage-point-collection"
        // and "UsagePoints" literals; the camelCase "UsagePointCollection" never appears.
        Assert.Contains("usage-point-collection", xml);
        Assert.Contains(UsageAggregationTestWebApplicationFactory.SeededAccountId, xml);
    }

    [Fact]
    public async Task Get_UsagePoint_KnownAccount_ReturnsAtomFeedForAccount()
    {
        var client = _factory.CreateClient();

        var response = await client.GetAsync(
            $"/espi/1_1/resource/UsagePoint/{UsageAggregationTestWebApplicationFactory.SeededAccountId}",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var xml = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("UsagePoint", xml);
        Assert.Contains(UsageAggregationTestWebApplicationFactory.SeededAccountId, xml);
    }

    [Fact]
    public async Task Get_UsagePoint_UnknownAccount_ReturnsNotFound()
    {
        var client = _factory.CreateClient();

        var response = await client.GetAsync("/espi/1_1/resource/UsagePoint/does-not-exist", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Get_MeterReading_KnownAccount_ReturnsFeedLinkingReadingType()
    {
        var client = _factory.CreateClient();

        var response = await client.GetAsync(
            $"/espi/1_1/resource/UsagePoint/{UsageAggregationTestWebApplicationFactory.SeededAccountId}/MeterReading",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var xml = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        // The MeterReading entries link out to their ReadingType and IntervalBlock
        // resources, both keyed by the constant meter reading id.
        Assert.Contains("MeterReading", xml);
        Assert.Contains(EspiConstants.MeterReadingId, xml);
        Assert.Contains("ReadingType", xml);
        Assert.Contains("IntervalBlock", xml);
    }

    [Fact]
    public async Task Get_ReadingType_KnownAccount_ReturnsAtomFeedWithEsPIReadingType()
    {
        var client = _factory.CreateClient();

        var response = await client.GetAsync(
            $"/espi/1_1/resource/UsagePoint/{UsageAggregationTestWebApplicationFactory.SeededAccountId}/MeterReading/{EspiConstants.MeterReadingId}/ReadingType",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var xml = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("ReadingType", xml);
        // The feed is namespaced under xmlns:espi, as EspiFeedBuilder always emits.
        Assert.Contains("espi", xml);
    }

    [Fact]
    public async Task Get_ReadingType_UnknownMeterReadingId_ReturnsNotFound()
    {
        var client = _factory.CreateClient();

        var response = await client.GetAsync(
            $"/espi/1_1/resource/UsagePoint/{UsageAggregationTestWebApplicationFactory.SeededAccountId}/MeterReading/2/ReadingType",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Get_IntervalBlock_ReturnsFeedWithIntervalReadings()
    {
        var client = _factory.CreateClient();

        var response = await client.GetAsync(
            $"/espi/1_1/resource/UsagePoint/{UsageAggregationTestWebApplicationFactory.SeededAccountId}/MeterReading/{EspiConstants.MeterReadingId}/IntervalBlock",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var xml = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("IntervalBlock", xml);
        // EspiFeedBuilder expresses each reading as TotalKwh * 1000 (kWh converted to
        // watt-hours as a long), so the seeded 4.5 kWh row shows up as 4500.
        Assert.Contains("4500", xml);
    }

    [Fact]
    public async Task Get_IntervalBlock_WithPublishedWindow_FiltersReadingsByPeriodStart()
    {
        var client = _factory.CreateClient();
        var now = DateTimeOffset.UtcNow;
        // published-min/max are unix seconds. A wide window (two hours back to one
        // hour ahead) must include the seeded row, whose PeriodStart is "now".
        var min = now.AddHours(-2).ToUnixTimeSeconds();
        var max = now.AddHours(1).ToUnixTimeSeconds();

        var response = await client.GetAsync(
            $"/espi/1_1/resource/UsagePoint/{UsageAggregationTestWebApplicationFactory.SeededAccountId}/MeterReading/{EspiConstants.MeterReadingId}/IntervalBlock?published-min={min}&published-max={max}",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var xml = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        // The published window (unix seconds) spans two hours back to one hour
        // ahead, which always contains the just-seeded row's PeriodStart; the
        // 4.5 kWh row appears as the 4500 watt-hour value.
        Assert.Contains("4500", xml);
        Assert.Contains("IntervalReading", xml);
    }
}
