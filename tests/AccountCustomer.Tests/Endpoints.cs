// System.Net (HttpStatusCode) and System.Net.Http.Json (PostAsJsonAsync/PutAsJsonAsync/
// ReadFromJsonAsync) are declared as <Using Include> globals in this project's csproj;
// spelled out here as well so the file compiles on its own under an IDE language service
// that evaluates it without those project-wide globals.
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using GridPulse.AccountCustomer;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace GridPulse.AccountCustomer.Tests;

// Direct HTTP tests for AccountCustomer's Minimal API endpoints, hosted through
// WebApplicationFactory<Program> so the real builder pipeline runs.
//
// Two things the app needs at startup that a plain test host does not have:
//
//   1. AccountSeedOptions has no appsettings.json source (this service carries none), so
//      TryValidateStartupOptions<AccountSeedOptions>() would fail and the app would
//      `return 1` before any endpoint is mapped. The required values are supplied as
//      environment variables below.
//   2. The app calls dbContext.Database.Migrate() at startup. Swapping the DbContext
//      for an EF InMemory provider keeps that a harmless no-op instead of dialling
//      Postgres.
//
// AccountSeeder.SeedAsync() runs at startup and inserts a small block of accounts and
// meters into the (shared, fixed-name) InMemory database. Because that state persists
// across tests in this process, list assertions below assert "contains" rather than
// exact counts.
public sealed class AccountCustomerTestWebApplicationFactory : WebApplicationFactory<Program>
{
    private const string InMemoryDatabaseName = "AccountCustomerTestDb";

    // Values Aspire/the host would normally supply from configuration. Set them as
    // environment variables before Build() reads configuration, because the options
    // are validated eagerly on the builder (before the host is even created).
    private static readonly (string Key, string Value)[] SuppliedSettings =
    [
        ("AccountSeed__StreetName", "Test St"),
        ("AccountSeed__StartingAddress", "100"),
        ("AccountSeed__BuildingsPerSide", "1"),
        ("AccountSeed__NotificationWebhookUrl", "https://example.com/webhook"),
        // The endpoints are RequireAuthorization(); AddApiAuthentication() keys off
        // these two Aspire-injected keys to register the JwtBearer handler. Pointing
        // them at addresses that never resolve is fine - the test host below swaps the
        // default schemes for TestAuthHandler, so no token is ever fetched or validated.
        ("services__identity__http__0", "http://localhost:5000"),
        ("services__identity__https__0", "https://localhost:5001"),
        ("ASPNET" + "CORE_ENVIRONMENT", "Testing")
    ];

    static AccountCustomerTestWebApplicationFactory()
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
                    d.ServiceType == typeof(DbContextOptions<AccountCustomerDbContext>)
                    || d.ServiceType == typeof(IDbContextOptionsConfiguration<AccountCustomerDbContext>)
                    || d.ServiceType == typeof(AccountCustomerDbContext))
                .ToList();
            foreach (var descriptor in aspireDescriptors)
            {
                services.Remove(descriptor);
            }

            services.AddDbContext<AccountCustomerDbContext>(options =>
                options.UseInMemoryDatabase(InMemoryDatabaseName));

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
}

// [Collection] serializes this class against the other host-building class in the
// assembly (StartupSeedOptionsValidationTests): both build into the same fixed-name
// InMemory database and each build re-runs the startup seeder, so parallel builds would
// race on the seeder's primary keys.
[Collection("AccountCustomerHosts")]
public class AccountCustomerEndpointsTests : IClassFixture<AccountCustomerTestWebApplicationFactory>
{
    private readonly AccountCustomerTestWebApplicationFactory _factory;

    public AccountCustomerEndpointsTests(AccountCustomerTestWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task Post_Account_CreatesAndReturnsCreated()
    {
        var client = _factory.CreateClient();
        var request = new CreateAccountRequest("https://example.com/webhook");

        var response = await client.PostAsJsonAsync("/accounts", request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var created = await response.Content.ReadFromJsonAsync<Account>(TestContext.Current.CancellationToken);
        Assert.NotNull(created);
        Assert.NotEqual(Guid.Empty, created!.Id);
        Assert.Equal(request.ContactWebhookUrl, created.ContactWebhookUrl);
    }

    [Fact]
    public async Task Get_Accounts_ContainsCreatedAccount()
    {
        var client = _factory.CreateClient();
        var createResponse = await client.PostAsJsonAsync("/accounts",
            new CreateAccountRequest("https://example.com/webhook"), TestContext.Current.CancellationToken);
        var created = await createResponse.Content.ReadFromJsonAsync<Account>(TestContext.Current.CancellationToken);

        var response = await client.GetAsync("/accounts", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var accounts = await response.Content.ReadFromJsonAsync<List<Account>>(TestContext.Current.CancellationToken);
        Assert.NotNull(accounts);
        // The startup seeder already inserts accounts, so assert membership, not count.
        Assert.Contains(created!.Id, accounts!.Select(a => a.Id));
    }

    [Fact]
    public async Task Get_Account_ById_ReturnsAccount()
    {
        var client = _factory.CreateClient();
        var createResponse = await client.PostAsJsonAsync("/accounts",
            new CreateAccountRequest("https://example.com/webhook"), TestContext.Current.CancellationToken);
        var created = await createResponse.Content.ReadFromJsonAsync<Account>(TestContext.Current.CancellationToken);

        var response = await client.GetAsync($"/accounts/{created!.Id}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var account = await response.Content.ReadFromJsonAsync<Account>(TestContext.Current.CancellationToken);
        Assert.NotNull(account);
        Assert.Equal(created.Id, account!.Id);
    }

    [Fact]
    public async Task Get_Account_UnknownId_ReturnsNotFound()
    {
        var client = _factory.CreateClient();

        var response = await client.GetAsync($"/accounts/{Guid.NewGuid()}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Put_Account_UpdatesAndReturnsOk()
    {
        var client = _factory.CreateClient();
        var createResponse = await client.PostAsJsonAsync("/accounts",
            new CreateAccountRequest("https://example.com/webhook"), TestContext.Current.CancellationToken);
        var created = await createResponse.Content.ReadFromJsonAsync<Account>(TestContext.Current.CancellationToken);

        var updateResponse = await client.PutAsJsonAsync(
            $"/accounts/{created!.Id}",
            new CreateAccountRequest("https://updated.example.com/webhook"),
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, updateResponse.StatusCode);

        var updated = await updateResponse.Content.ReadFromJsonAsync<Account>(TestContext.Current.CancellationToken);
        Assert.NotNull(updated);
        Assert.Equal("https://updated.example.com/webhook", updated!.ContactWebhookUrl);
    }

    [Fact]
    public async Task Delete_Account_ReturnsNoContentAndRemovesRow()
    {
        var client = _factory.CreateClient();
        var createResponse = await client.PostAsJsonAsync("/accounts",
            new CreateAccountRequest("https://example.com/webhook"), TestContext.Current.CancellationToken);
        var created = await createResponse.Content.ReadFromJsonAsync<Account>(TestContext.Current.CancellationToken);

        var deleteResponse = await client.DeleteAsync($"/accounts/{created!.Id}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, deleteResponse.StatusCode);

        var getResponse = await client.GetAsync($"/accounts/{created.Id}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, getResponse.StatusCode);
    }

    [Fact]
    public async Task Post_Meter_CreatesAndReturnsCreated()
    {
        var client = _factory.CreateClient();
        var account = await (await client.PostAsJsonAsync("/accounts",
            new CreateAccountRequest("https://example.com/webhook"), TestContext.Current.CancellationToken))
            .Content.ReadFromJsonAsync<Account>(TestContext.Current.CancellationToken);
        var meterRequest = new RegisterMeterRequest("MTR-TEST-1", account!.Id, "Test St", 200);

        var response = await client.PostAsJsonAsync("/meters", meterRequest, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var created = await response.Content.ReadFromJsonAsync<Meter>(TestContext.Current.CancellationToken);
        Assert.NotNull(created);
        Assert.Equal("MTR-TEST-1", created!.MeterId);
        Assert.Equal(account.Id, created.AccountId);
    }

    [Fact]
    public async Task Post_Meter_NonExistentAccount_ReturnsBadRequest()
    {
        var client = _factory.CreateClient();
        var request = new RegisterMeterRequest("MTR-TEST-2", Guid.NewGuid(), "Test St", 200);

        var response = await client.PostAsJsonAsync("/meters", request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Get_Meters_ContainsCreatedMeter()
    {
        var client = _factory.CreateClient();
        var account = await (await client.PostAsJsonAsync("/accounts",
            new CreateAccountRequest("https://example.com/webhook"), TestContext.Current.CancellationToken))
            .Content.ReadFromJsonAsync<Account>(TestContext.Current.CancellationToken);

        await client.PostAsJsonAsync("/meters",
            new RegisterMeterRequest("MTR-TEST-3", account!.Id, "Test St", 200),
            TestContext.Current.CancellationToken);

        var response = await client.GetAsync("/meters", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var meters = await response.Content.ReadFromJsonAsync<List<Meter>>(TestContext.Current.CancellationToken);
        Assert.NotNull(meters);
        // Seeder pre-populates meters, so assert membership, not count.
        Assert.Contains("MTR-TEST-3", meters!.Select(m => m.MeterId));
    }

    [Fact]
    public async Task Get_Meter_ById_ReturnsMeter()
    {
        var client = _factory.CreateClient();
        var account = await (await client.PostAsJsonAsync("/accounts",
            new CreateAccountRequest("https://example.com/webhook"), TestContext.Current.CancellationToken))
            .Content.ReadFromJsonAsync<Account>(TestContext.Current.CancellationToken);

        await client.PostAsJsonAsync("/meters",
            new RegisterMeterRequest("MTR-TEST-4", account!.Id, "Test St", 200),
            TestContext.Current.CancellationToken);

        var response = await client.GetAsync("/meters/MTR-TEST-4", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var meter = await response.Content.ReadFromJsonAsync<Meter>(TestContext.Current.CancellationToken);
        Assert.NotNull(meter);
        Assert.Equal("MTR-TEST-4", meter!.MeterId);
    }

    [Fact]
    public async Task Get_Meter_UnknownId_ReturnsNotFound()
    {
        var client = _factory.CreateClient();

        var response = await client.GetAsync("/meters/MTR-DOES-NOT-EXIST", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Delete_Meter_ReturnsNoContentAndRemovesRow()
    {
        var client = _factory.CreateClient();
        var account = await (await client.PostAsJsonAsync("/accounts",
            new CreateAccountRequest("https://example.com/webhook"), TestContext.Current.CancellationToken))
            .Content.ReadFromJsonAsync<Account>(TestContext.Current.CancellationToken);

        await client.PostAsJsonAsync("/meters",
            new RegisterMeterRequest("MTR-TEST-5", account!.Id, "Test St", 200),
            TestContext.Current.CancellationToken);

        var deleteResponse = await client.DeleteAsync("/meters/MTR-TEST-5", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, deleteResponse.StatusCode);

        var getResponse = await client.GetAsync("/meters/MTR-TEST-5", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, getResponse.StatusCode);
    }

    [Fact]
    public async Task Put_Account_UnknownId_ReturnsNotFound()
    {
        var client = _factory.CreateClient();

        var response = await client.PutAsJsonAsync(
            $"/accounts/{Guid.NewGuid()}",
            new CreateAccountRequest("https://example.com/webhook"),
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Delete_Account_UnknownId_ReturnsNotFound()
    {
        var client = _factory.CreateClient();

        var response = await client.DeleteAsync($"/accounts/{Guid.NewGuid()}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Post_Meter_DuplicateMeterId_IsRejectedWithoutCorruptingTheExistingRow()
    {
        var client = _factory.CreateClient();
        var account = await (await client.PostAsJsonAsync("/accounts",
            new CreateAccountRequest("https://example.com/webhook"), TestContext.Current.CancellationToken))
            .Content.ReadFromJsonAsync<Account>(TestContext.Current.CancellationToken);

        // The startup seeder already registered MTR-100-Test St, so registering it again under
        // this new account would violate PK_Meters. The endpoint now answers that collision
        // itself with a 409 Conflict instead of letting the duplicate-key exception escape at
        // SaveChanges. Left unhandled, that exception is returned as a 200 by the real host
        // (the request wrote nothing) and rethrown by the TestServer, so this assertion also
        // pins the regression.
        var duplicateRequest = new RegisterMeterRequest("MTR-100-Test St", account!.Id, "Test St", 100);
        var duplicateResponse = await client.PostAsJsonAsync("/meters", duplicateRequest, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Conflict, duplicateResponse.StatusCode);
        Assert.Contains("MTR-100-Test St", await duplicateResponse.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        // The rejected insert left the seeder's row untouched: MTR-100-Test St still belongs
        // to the seeder's account, not to this one (the real PK constraint itself is proven
        // relationally in AccountCustomerDbContextTests).
        var response = await client.GetAsync("/meters/MTR-100-Test St", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var meter = await response.Content.ReadFromJsonAsync<Meter>(TestContext.Current.CancellationToken);
        Assert.NotNull(meter);
        Assert.NotEqual(account.Id, meter!.AccountId);
    }

    // The audit-item (a) work wired every /accounts and /meters route behind
    // RequireAuthorization(). Pin the fail-closed path: with no bearer token at all, the 401
    // challenge has to win over the route's own 404 semantics - an unknown account id is
    // unreachable without authentication.
    [Theory]
    [InlineData("/accounts")]
    [InlineData("/meters")]
    public async Task Anonymous_Request_ReturnsUnauthorized(string route)
    {
        var client = _factory.CreateAnonymousClient();

        var response = await client.GetAsync(route, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Anonymous_UnknownAccountId_ReturnsUnauthorizedRatherThanNotFound()
    {
        var client = _factory.CreateAnonymousClient();

        var response = await client.GetAsync($"/accounts/{Guid.NewGuid()}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}
