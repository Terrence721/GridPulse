using System.Net;
using System.Net.Http.Headers;
using System.Xml.Linq;
using GridPulse.UsageAggregation;
using GridPulse.UsageAggregation.Espi;
using Microsoft.AspNetCore.Authentication;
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
        // The endpoints are RequireAuthorization(); AddApiAuthentication() keys off
        // these two Aspire-injected keys to register the JwtBearer handler. Pointing
        // them at addresses that never resolve is fine - the test host below swaps the
        // default schemes for TestAuthHandler, so no token is ever fetched or validated.
        ("services__identity__http__0", "http://localhost:5000"),
        ("services__identity__https__0", "https://localhost:5001"),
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

            // AddApiAuthentication() registered a JwtBearer handler under the scheme
            // "Bearer" (SuppliedSettings above supply its two authority keys). Register the
            // test handler under its own name - "Bearer" is already taken, and
            // AuthenticationOptions.AddScheme rejects a duplicate - and point the
            // default/challenge schemes at it. A request then carries a role in place of a
            // token: "Bearer dispatcher" authenticates as the dispatcher role.
            services.AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme = TestAuthHandler.SchemeName;
                options.DefaultScheme = TestAuthHandler.SchemeName;
                options.DefaultChallengeScheme = TestAuthHandler.SchemeName;
            })
            .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, _ => { });
        });
    }

    // Every endpoint sits behind RequireAuthorization(), and the fake "Test" handler
    // names the role the bearer value carries. Hand out clients that already carry the
    // dispatcher role by default, so the existing call sites keep their shape.
    public new HttpClient CreateClient()
    {
        var client = base.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "dispatcher");
        return client;
    }

    // The bearer-less sibling: the pin tests that watch the 401 path get this instead.
    public HttpClient CreateAnonymousClient()
    {
        return base.CreateClient();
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

    public sealed record SeededWindow(string AccountId, DateTimeOffset Anchor);

// Seeds a run of consecutive hourly rows under a fresh account id, so a test can assert the exact
// set of readings IntervalBlock returns: nothing else in the shared database shares that account,
// and the account's rows are the only ones the route's `AccountId ==` filter can pick up.
//
// The anchor comes back normalized to offset zero and whole seconds. The published-min/max bounds
// reach the query as DateTimeOffset.FromUnixTimeSeconds(...), which has offset zero, and EF's
// InMemory provider compares DateTimeOffset by offset as well as by instant - a row kept at the
// machine's local offset would fall on the far side of a boundary for reasons that have nothing to
// do with the filter. Whole seconds likewise: ToUnixTimeSeconds truncates, so a sub-second anchor
// would make the boundary a hair off from the row it is meant to touch.
public SeededWindow SeedHourlyUsageWindow(double[] kwhValues, string? accountId = null)
{
    accountId ??= $"espi-window-{Guid.NewGuid():N}";
    var anchor = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());

    using var scope = Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<UsageAggregationDbContext>();
    for (var i = 0; i < kwhValues.Length; i++)
    {
        var periodStart = anchor.AddHours(i);
        db.HourlyUsages.Add(new HourlyUsage
        {
            Id = Guid.NewGuid(),
            AccountId = accountId,
            PeriodStart = periodStart,
            PeriodEnd = periodStart.AddHours(1),
            TotalKwh = kwhValues[i]
        });
    }
    db.SaveChanges();

    return new SeededWindow(accountId, anchor);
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

    // The three nested resources sit behind the same two guards - the meter reading id has to be the
    // one constant this service publishes, and the account has to be one the service has seen. Both
    // answer 404 rather than an empty feed, and the order matters for nothing here because either
    // guard alone is enough to reject the request.
    [Theory]
    [InlineData("ReadingType")]
    [InlineData("IntervalBlock")]
    public async Task Get_MeterReadingSubResource_UnknownMeterReadingId_ReturnsNotFound(string subResource)
    {
        var client = _factory.CreateClient();

        var response = await client.GetAsync(
            $"{EspiConstants.RoutePrefix}/UsagePoint/{UsageAggregationTestWebApplicationFactory.SeededAccountId}/MeterReading/not-the-meter-reading/{subResource}",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Theory]
    [InlineData("UsagePoint/{accountId}")]
    [InlineData("UsagePoint/{accountId}/MeterReading")]
    [InlineData("UsagePoint/{accountId}/MeterReading/1/ReadingType")]
    [InlineData("UsagePoint/{accountId}/MeterReading/1/IntervalBlock")]
    public async Task Get_AccountScopedResource_UnknownAccount_ReturnsNotFound(string route)
    {
        var client = _factory.CreateClient();
        var unknownAccountId = $"never-seeded-{Guid.NewGuid():N}";

        var response = await client.GetAsync(
            $"{EspiConstants.RoutePrefix}/{route.Replace("{accountId}", unknownAccountId)}",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // published-min is a >= and published-max is a <=, ANDed onto the account filter, and each one is
    // optional - a client may send either or neither. Three consecutive hourly rows make every bound's
    // edge visible: the watt-hour values say exactly which hours survived, and the interval element has
    // to follow the filtered set rather than the whole series, because that span is how a client knows
    // what it was handed. An empty interval reports start 0 / duration 0 (the same shape the builder
    // produces for an account with no readings at all), which the last two cases pin.
    [Theory]
    [InlineData(0, 2, "1100,2200,3300", 0, 10800)] // window spans the whole seeded run
    [InlineData(1, null, "2200,3300", 1, 7200)] // min only: the earliest hour is cut
    [InlineData(null, 1, "1100,2200", 0, 7200)] // max only: the latest hour is cut
    [InlineData(1, 1, "2200", 1, 3600)] // min == max keeps the row sitting exactly on both bounds
    [InlineData(0, 0, "1100", 0, 3600)]
    [InlineData(2, 2, "3300", 2, 3600)]
    [InlineData(5, null, "", null, 0)] // min beyond every seeded row: nothing in range
    [InlineData(1, 0, "", null, 0)] // inverted window: the bounds are ANDed, so nothing matches
    public async Task Get_IntervalBlock_PublishedBounds_AreInclusiveOptionalAndCombined(
        int? publishedMinHours,
        int? publishedMaxHours,
        string expectedWattHours,
        int? expectedIntervalStartHours,
        long expectedIntervalDurationSeconds)
    {
        var expectedValues = expectedWattHours.Length == 0
            ? new List<long>()
            : expectedWattHours.Split(',').Select(long.Parse).ToList();
        var window = _factory.SeedHourlyUsageWindow([1.1, 2.2, 3.3]);

        var query = "";
        if (publishedMinHours is not null)
        {
            query += $"published-min={window.Anchor.AddHours(publishedMinHours.Value).ToUnixTimeSeconds()}";
        }
        if (publishedMaxHours is not null)
        {
            query += (query.Length > 0 ? "&" : "") + $"published-max={window.Anchor.AddHours(publishedMaxHours.Value).ToUnixTimeSeconds()}";
        }

        var client = _factory.CreateClient();
        var response = await client.GetAsync(
            $"{EspiConstants.RoutePrefix}/UsagePoint/{window.AccountId}/MeterReading/{EspiConstants.MeterReadingId}/IntervalBlock{(query.Length > 0 ? "?" + query : "")}",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var xml = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        var doc = XDocument.Parse(xml);
        var block = doc.Descendants(EspiConstants.EspiNamespace + "IntervalBlock").Single();

        var values = block.Elements(EspiConstants.EspiNamespace + "IntervalReading")
            .Select(r => long.Parse(r.Element(EspiConstants.EspiNamespace + "value")!.Value))
            .ToList();
        Assert.Equal(expectedValues, values);

        var interval = block.Element(EspiConstants.EspiNamespace + "interval")!;
        Assert.Equal(
            expectedIntervalStartHours is null
                ? "0"
                : window.Anchor.AddHours(expectedIntervalStartHours.Value).ToUnixTimeSeconds().ToString(),
            interval.Element(EspiConstants.EspiNamespace + "start")!.Value);
        Assert.Equal(expectedIntervalDurationSeconds.ToString(),
            interval.Element(EspiConstants.EspiNamespace + "duration")!.Value);
    }

    // The collection route's `AccountId != ""` is not decoration: HourlyUsage.AccountId defaults to
    // string.Empty, and ReadingProcessor only ever writes a non-empty one because MeterReadingConsumer
    // refuses the reading first - so the guard is what stands between a stray row and a feed that lists
    // an account with no name. Seeding one empty-account row and confirming it really is in the store is
    // what makes "the entry is absent" a claim about the filter rather than about the data.
    [Fact]
    public async Task Get_UsagePointCollection_DropsTheEntryForAnAccountlessRow()
    {
        var namedAccountId = $"espi-named-{Guid.NewGuid():N}";
        var named = _factory.SeedHourlyUsageWindow([3.5], accountId: namedAccountId);
        _factory.SeedHourlyUsageWindow([2.75], accountId: "");

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<UsageAggregationDbContext>();
            Assert.True(db.HourlyUsages.Any(u => u.AccountId == ""));
        }

        var client = _factory.CreateClient();
        var response = await client.GetAsync($"{EspiConstants.RoutePrefix}/UsagePoint", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var xml = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        var ids = XDocument.Parse(xml).Root!
            .Elements(EspiConstants.AtomNamespace + "entry")
            .Select(e => e.Element(EspiConstants.AtomNamespace + "id")!.Value)
            .ToList();

        Assert.Contains($"urn:gridpulse:usage-point:{named.AccountId}", ids);
        Assert.DoesNotContain("urn:gridpulse:usage-point:", ids);
    }

    // The audit-item (a) work wired the ESPI routes behind RequireAuthorization(). Pin the
    // fail-closed path: with no bearer token at all, the 401 challenge has to win over the
    // route's own 404 semantics - an unknown account id is unreachable without
    // authentication.
    [Theory]
    [InlineData("/espi/1_1/resource/UsagePoint")]
    [InlineData("/espi/1_1/resource/UsagePoint/does-not-exist")]
    public async Task Anonymous_Request_ReturnsUnauthorized(string route)
    {
        var client = _factory.CreateAnonymousClient();

        var response = await client.GetAsync(route, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    // JSON usage-series endpoints alongside the existing ESPI group
    [Fact]
    public async Task Get_UsageSeries_ReturnsKwhSeries_WhenAuthenticated()
    {
        _factory.SeedHourlyUsage();

        var client = _factory.CreateClient();

        var response = await client.GetAsync($"/api/usage/{UsageAggregationTestWebApplicationFactory.SeededAccountId}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains(UsageAggregationTestWebApplicationFactory.SeededAccountId, body);
    }

    [Fact]
    public async Task Get_UsageSeriesSummary_ReturnsSummary_WhenAuthenticated()
    {
        _factory.SeedHourlyUsage();

        var client = _factory.CreateClient();

        var response = await client.GetAsync($"/api/usage/{UsageAggregationTestWebApplicationFactory.SeededAccountId}/summary", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        // Should contain reading count and total kWh
        Assert.Contains("reading", body.ToLower());
        Assert.Contains("kwh", body.ToLower());
    }

    // Anonymous access should get 401 since all usage endpoints require authorization
    [Fact]
    public async Task Get_UsageSeries_Returns401_WhenAnonymous()
    {
        var client = _factory.CreateAnonymousClient();

        var response = await client.GetAsync($"/api/usage/{UsageAggregationTestWebApplicationFactory.SeededAccountId}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Get_UsageSeriesSummary_Returns401_WhenAnonymous()
    {
        var client = _factory.CreateAnonymousClient();

        var response = await client.GetAsync($"/api/usage/{UsageAggregationTestWebApplicationFactory.SeededAccountId}/summary", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}
