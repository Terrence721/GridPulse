using System.Net;
using System.Net.Http.Headers;
using GridPulse.Billing;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace GridPulse.Billing.Tests;

// Direct HTTP tests for Billing's Minimal API endpoints, hosted through
// WebApplicationFactory<Program> so the real builder pipeline runs.
//
// Three things the app needs at startup that a plain test host does not have:
//
//   1. StripeOptions has five [Required] fields, but appsettings.json only supplies
//      SuccessUrl/CancelUrl/Currency. TryValidateStartupOptions<StripeOptions>() would
//      fail and the app would `return 1` before any endpoint is mapped, so the two
//      missing keys are supplied as environment variables (dummy test values: no real
//      Stripe calls are made - IStripeClient is constructed but never invoked by these
//      endpoints).
//   2. ISchemaRegistryClient's factory throws without a configured schema-registry URL;
//      the same env var below keeps that construction from failing.
//   3. The two Kafka consumers would otherwise start against a real broker. Removing
//      their IHostedService descriptors keeps the host bootable with no Kafka.
//   4. AddApiAuthentication() registered a JwtBearer handler under the scheme
//      "Bearer" (SuppliedSettings above supply its two authority keys). Register the
//      test handler under its own name - "Bearer" is already taken, and
//      AuthenticationOptions.AddScheme rejects a duplicate - and point the
//      default/challenge schemes at it. A request then carries a role in place of a
//      token: "Bearer dispatcher" authenticates as the dispatcher role.
public sealed class BillingTestWebApplicationFactory : WebApplicationFactory<Program>
{
    private const string InMemoryDatabaseName = "BillingTestDb";

    internal const string SeededAccountId = "billing-acc-1";

    // Values Aspire/the host would normally supply. Set as environment variables before
    // Build() reads configuration, because the options are validated eagerly on the
    // builder (before the host is even created).
    private static readonly (string Key, string Value)[] SuppliedSettings =
    [
        ("services__schema-registry__http__0", "http://localhost:8081"),
        ("ConnectionStrings__kafka", "localhost:9092"),
        ("Stripe__SecretKey", "sk_test_endpoint_tests"),
        ("Stripe__WebhookSigningSecret", "whsec_endpoint_tests"),
        ("services__identity__http__0", "http://localhost:5000"),
        ("services__identity__https__0", "https://localhost:5001"),
        ("ASPNET" + "CORE_ENVIRONMENT", "Testing")
    ];

    static BillingTestWebApplicationFactory()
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
                    d.ServiceType == typeof(DbContextOptions<BillingDbContext>)
                    || d.ServiceType == typeof(IDbContextOptionsConfiguration<BillingDbContext>)
                    || d.ServiceType == typeof(BillingDbContext))
                .ToList();
            foreach (var descriptor in aspireDescriptors)
            {
                services.Remove(descriptor);
            }

            services.AddDbContext<BillingDbContext>(options =>
                options.UseInMemoryDatabase(InMemoryDatabaseName));

            // The Kafka consumers would block/start against a real broker; the endpoints
            // under test never depend on them, so drop both hosted-service descriptors.
            var consumerDescriptors = services.Where(d =>
                d.ImplementationType == typeof(UsageAggregatedConsumer) ||
                d.ImplementationType == typeof(InvoicePaymentConsumer)).ToList();
            foreach (var descriptor in consumerDescriptors)
            {
                services.Remove(descriptor);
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

    // The endpoints read Invoices straight from the database, so give them one row to
    // report on. The InMemory database is shared process-wide, which is fine here:
    // every test asserts "contains" rather than exact counts. Each call adds its own
    // row, so repeated seeding across tests only ever grows the set.
    public void SeedInvoice()
    {
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BillingDbContext>();
        var now = DateTimeOffset.UtcNow;
        db.Invoices.Add(new Invoice
        {
            Id = Guid.NewGuid(),
            AccountId = SeededAccountId,
            PeriodStart = now,
            PeriodEnd = now.AddHours(1),
            TotalKwh = 4.5,
            AmountDue = 45.00m,
            RatePlanType = "Flat",
            GeneratedAt = now,
            DueDate = now.AddDays(30),
            Status = "Open",
            StripeCheckoutSessionId = "cs_test_123",
            StripePaymentIntentId = "pi_test_123"
        });
        db.SaveChanges();
    }
}

public class BillingEndpointsTests : IClassFixture<BillingTestWebApplicationFactory>
{
    private readonly BillingTestWebApplicationFactory _factory;

    public BillingEndpointsTests(BillingTestWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task Post_WebhooksStripe_UnverifiedSignature_ReturnsBadRequest()
    {
        // The handler verifies the Stripe-Signature header with
        // EventUtility.ConstructEvent; an absent/invalid signature throws
        // StripeException, which the handler reports as "unverified" and the endpoint
        // answers 400 without touching the database.
        var client = _factory.CreateClient();
        var response = await client.PostAsync("/webhooks/stripe",
            new StringContent("{}"), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Get_CheckoutSuccess_ReturnsPlainThankYou()
    {
        var client = _factory.CreateClient();

        var response = await client.GetAsync("/checkout/success", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Equal("Payment received - thank you.", body);
        Assert.Equal("text/plain", response.Content.Headers.ContentType!.MediaType);
    }

    [Fact]
    public async Task Get_CheckoutCancelled_ReturnsPlainCancellation()
    {
        var client = _factory.CreateClient();

        var response = await client.GetAsync("/checkout/cancelled", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Equal("Payment cancelled.", body);
        Assert.Equal("text/plain", response.Content.Headers.ContentType!.MediaType);
    }

    // GET /api/invoices/{accountId} — returns the paginated invoice list for an account
    [Fact]
    public async Task Get_Invoices_ReturnsPaginatedList_WhenAuthenticated()
    {
        // Seed at least one invoice first
        _factory.SeedInvoice();

        var client = _factory.CreateClient();

        var response = await client.GetAsync($"/api/invoices/{BillingTestWebApplicationFactory.SeededAccountId}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        // Verify the response contains at least our seeded invoice's account ID
        Assert.Contains(BillingTestWebApplicationFactory.SeededAccountId, body);
    }

    // GET /api/invoices/{accountId}/{id:guid} — returns a single invoice
    [Fact]
    public async Task Get_InvoiceById_ReturnsSingleInvoice_WhenAuthenticated()
    {
        _factory.SeedInvoice();

        var invoiceId = _factory.Services.CreateScope()
            .ServiceProvider.GetRequiredService<BillingDbContext>()
            .Invoices.First().Id;

        var client = _factory.CreateClient();

        var response = await client.GetAsync($"/api/invoices/{BillingTestWebApplicationFactory.SeededAccountId}/{invoiceId}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains(BillingTestWebApplicationFactory.SeededAccountId, body);
        Assert.Contains(invoiceId.ToString(), body);
    }

    // Anonymous access (no bearer token) should get 401 since all invoice endpoints require authorization
    [Fact]
    public async Task Get_Invoices_Returns401_WhenAnonymous()
    {
        var client = _factory.CreateAnonymousClient();

        var response = await client.GetAsync($"/api/invoices/{BillingTestWebApplicationFactory.SeededAccountId}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Get_InvoiceById_Returns401_WhenAnonymous()
    {
        var client = _factory.CreateAnonymousClient();

        var invoiceId = _factory.Services.CreateScope()
            .ServiceProvider.GetRequiredService<BillingDbContext>()
            .Invoices.First().Id;

        var response = await client.GetAsync($"/api/invoices/{BillingTestWebApplicationFactory.SeededAccountId}/{invoiceId}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}
