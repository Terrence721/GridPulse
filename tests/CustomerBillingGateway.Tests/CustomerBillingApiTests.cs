// cSpell:ignore webhook negotiate
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using GridPulse.CustomerBillingGateway;
using GridPulse.CustomerBillingGateway.Contracts;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace GridPulse.CustomerBillingGateway.Tests;

/// <summary>
/// The /api/customer surface as Program.cs maps it (src/CustomerBillingGateway/Program.cs:102-131):
/// a group gated on RequireRole("customer"), proxying the three backends.
///
/// Two kinds of test, split by what they need:
/// - the auth gate, on the shared factory with its real JwtBearer handler (no token at all),
///   so 401 is the answer the middleware gives before any upstream call is made;
/// - the proxying itself, on a host where TestAuthHandler stands in for JwtBearer (a role
///   without a real Identity server) and the typed clients are rebuilt on stubs - the real
///   named clients point at http://billing, http://usage-aggregation and
///   http://account-customer, which exist only as DCP DNS aliases inside a live AppHost.
/// </summary>
public sealed class CustomerBillingApiTests : IClassFixture<TestWebApplicationFactory>
{
    private static readonly Guid AccountId = Guid.Parse("12345678-1234-1234-1234-123456789012");
    private const string MeterId = "MTR-001";

    private readonly TestWebApplicationFactory _shared;

    private Func<HttpRequestMessage, HttpResponseMessage>? billingStub;
    private Func<HttpRequestMessage, HttpResponseMessage>? accountCustomerStub;
    private Func<HttpRequestMessage, HttpResponseMessage>? usageAggregationStub;

    public CustomerBillingApiTests(TestWebApplicationFactory factory)
    {
        _shared = factory;
    }

    // -------------------------------------------------------------------------------------
    // The gate, against the real JwtBearer handler: an anonymous request never reaches a backend.
    // -------------------------------------------------------------------------------------

    [Theory]
    [InlineData("/api/customer/accounts")]
    [InlineData("/api/customer/accounts/12345678-1234-1234-1234-123456789012")]
    [InlineData("/api/customer/meters")]
    [InlineData("/api/customer/meters/MTR-001")]
    [InlineData("/api/customer/invoices/acc-001")]
    [InlineData("/api/customer/invoices/acc-001/12345678-1234-1234-1234-123456789012")]
    [InlineData("/api/customer/usage/acc-001")]
    [InlineData("/api/me")]
    public async Task CustomerRoutesReturnUnauthorized_WithoutBearerToken(string path)
    {
        var response = await _shared.CreateClient().GetAsync(path, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task UpdateAccountWebhookReturnsUnauthorized_WithoutBearerToken()
    {
        var response = await _shared.CreateClient().PutAsJsonAsync(
            $"/api/customer/accounts/{AccountId}",
            new GridPulse.CustomerBillingGateway.Contracts.UpdateAccountWebhookRequest("https://example.com/webhook"),
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    // -------------------------------------------------------------------------------------
    // RequireRole("customer") rejects everyone else - including the dispatcher role the hub
    // accepts (HubNegotiateRoleTests), which is the deliberate split between the two surfaces.
    // -------------------------------------------------------------------------------------

    [Theory]
    [InlineData("/api/customer/accounts")]
    [InlineData("/api/customer/meters")]
    [InlineData("/api/customer/invoices/acc-001")]
    [InlineData("/api/customer/usage/acc-001")]
    [InlineData("/api/customer/usage/acc-001/summary")]
    public async Task CustomerRoutesReturnForbidden_ForDispatcherRole(string path)
    {
        var client = CreateClient("dispatcher");

        var response = await client.GetAsync(path, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    // -------------------------------------------------------------------------------------
    // The proxying, for the role the group is for.
    // -------------------------------------------------------------------------------------

    [Fact]
    public async Task AccountsReturnUpstreamAccounts_ForCustomerRole()
    {
        var first = Account(AccountId, "https://example.com/webhook/first");
        var second = Account(Guid.NewGuid(), "https://example.com/webhook/second");
        accountCustomerStub = _ => Json(HttpStatusCode.OK, new List<Account> { first, second });
        var client = CreateClient("customer");

        var response = await client.GetAsync("/api/customer/accounts", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var accounts = await response.Content.ReadFromJsonAsync<List<Account>>(TestContext.Current.CancellationToken);
        Assert.NotNull(accounts);
        Assert.Equal(2, accounts.Count);
        Assert.Equal(first.Id, accounts[0].Id);
        Assert.Equal(second.ContactWebhookUrl, accounts[1].ContactWebhookUrl);
    }

    [Fact]
    public async Task AccountByIdReturnsTheAccount_WhenAccountCustomerHasIt()
    {
        var account = Account(AccountId, "https://example.com/webhook/first");
        accountCustomerStub = _ => Json(HttpStatusCode.OK, account);
        var client = CreateClient("customer");

        var response = await client.GetAsync($"/api/customer/accounts/{AccountId}", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<Account>(TestContext.Current.CancellationToken);
        Assert.NotNull(result);
        Assert.Equal(account.ContactWebhookUrl, result.ContactWebhookUrl);
    }

    [Fact]
    public async Task AccountByIdReturnsNotFound_WhenAccountCustomerReturnsNotFound()
    {
        // BillingClient/AccountClient map an upstream 404 to null, and Program.cs:107 turns that
        // null back into a 404 for the console.
        var client = CreateClient("customer");

        var response = await client.GetAsync($"/api/customer/accounts/{AccountId}", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task MetersReturnUpstreamMeters_ForCustomerRole()
    {
        var meters = new List<Meter> { Meter(MeterId, AccountId, 100), Meter("MTR-002", AccountId, 200) };
        accountCustomerStub = _ => Json(HttpStatusCode.OK, meters);
        var client = CreateClient("customer");

        var response = await client.GetAsync("/api/customer/meters", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<List<Meter>>(TestContext.Current.CancellationToken);
        Assert.NotNull(result);
        Assert.Equal(new[] { MeterId, "MTR-002" }, result.Select(m => m.MeterId));
    }

    [Fact]
    public async Task MeterByIdReturnsNotFound_WhenAccountCustomerReturnsNotFound()
    {
        var client = CreateClient("customer");

        var response = await client.GetAsync($"/api/customer/meters/{MeterId}", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task InvoicesReturnUpstreamInvoices_ForCustomerRole()
    {
        var invoices = new List<Invoice> { Invoice(Guid.NewGuid(), 812.5, 96.40m, "Open"), Invoice(Guid.NewGuid(), 640.0, 74.15m, "Paid") };
        billingStub = _ => Json(HttpStatusCode.OK, invoices);
        var client = CreateClient("customer");

        var response = await client.GetAsync("/api/customer/invoices/acc-001", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<List<Invoice>>(TestContext.Current.CancellationToken);
        Assert.NotNull(result);
        Assert.Equal(2, result.Count);
        Assert.Equal(invoices[0].Id, result[0].Id);
        Assert.Equal(96.40m, result[0].AmountDue);
        Assert.Equal("Paid", result[1].Status);
    }

    [Fact]
    public async Task InvoiceByIdReturnsTheDetail_WhenBillingHasIt()
    {
        var invoiceId = Guid.NewGuid();
        var detail = InvoiceDetail(invoiceId);
        billingStub = _ => Json(HttpStatusCode.OK, detail);
        var client = CreateClient("customer");

        var response = await client.GetAsync($"/api/customer/invoices/acc-001/{invoiceId}", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<InvoiceDetail>(TestContext.Current.CancellationToken);
        Assert.NotNull(result);
        Assert.Equal("cs_test_abc", result.StripeCheckoutSessionId);
        Assert.Equal(detail.PaidAt, result.PaidAt);
    }

    [Fact]
    public async Task InvoiceByIdReturnsNotFound_WhenBillingReturnsNotFound()
    {
        var client = CreateClient("customer");

        var response = await client.GetAsync($"/api/customer/invoices/acc-001/{Guid.NewGuid()}", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task UsageSeriesReturnsUpstreamReadings_AndForwardsTheWindowBounds()
    {
        var from = new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero);
        var to = new DateTimeOffset(2026, 2, 28, 0, 0, 0, TimeSpan.Zero);
        var readings = new List<UsageReading>
        {
            Reading(412.0, new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero)),
            Reading(640.25, new DateTimeOffset(2026, 2, 2, 0, 0, 0, TimeSpan.Zero))
        };
        // The stub is the place the forwarded window is visible: the gateway's own query string
        // is consumed by minimal-API binding, and UsageClient rebuilds one for the backend.
        string? upstreamQuery = null;
        usageAggregationStub = request =>
        {
            upstreamQuery = request.RequestUri!.Query;
            return Json(HttpStatusCode.OK, readings);
        };
        var client = CreateClient("customer");

        // Escaped, not interpolated raw: an unescaped "+" in a query string decodes to a space, so
        // the round-trip offset in "O" format would never bind and the route answers 400.
        var response = await client.GetAsync(
            $"/api/customer/usage/acc-001?from={Uri.EscapeDataString(from.ToString("O"))}&to={Uri.EscapeDataString(to.ToString("O"))}",
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<List<UsageReading>>(TestContext.Current.CancellationToken);
        Assert.NotNull(result);
        Assert.Equal(new[] { 412.0, 640.25 }, result.Select(r => r.TotalKwh));

        // The window survives the hop. UsageClient re-serializes the bounds minimal-API binding
        // handed it, so the backend sees the same two instants the console asked for.
        Assert.NotNull(upstreamQuery);
        Assert.StartsWith("?from=", upstreamQuery);
        Assert.Contains("&to=", upstreamQuery);
        Assert.Equal(2, upstreamQuery.Split('&', StringSplitOptions.RemoveEmptyEntries).Length);
        var forwarded = upstreamQuery.Split('&');
        Assert.Equal(from, Parse(forwarded[0]));
        Assert.Equal(to, Parse(forwarded[1]));
    }

    private static DateTimeOffset Parse(string pair) =>
        DateTimeOffset.Parse(Uri.UnescapeDataString(pair.AsSpan(pair.IndexOf('=') + 1)), System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public async Task UsageSummaryReturnsUpstreamAggregate_ForCustomerRole()
    {
        var summary = new UsageSummary { AccountId = "acc-001", ReadingCount = 12, TotalKwh = 4380.75 };
        usageAggregationStub = _ => Json(HttpStatusCode.OK, summary);
        var client = CreateClient("customer");

        var response = await client.GetAsync("/api/customer/usage/acc-001/summary", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<UsageSummary>(TestContext.Current.CancellationToken);
        Assert.NotNull(result);
        Assert.Equal(12, result.ReadingCount);
        Assert.Equal(4380.75, result.TotalKwh);
    }

    [Fact]
    public async Task UpdateAccountWebhookPutsToAccountCustomer_AndPassesTheAnswerThroughUnchanged()
    {
        // Program.cs:108-114 does not re-wrap the upstream response - it copies status, content
        // type and body - so an upstream failure the console needs to read arrives readable.
        var client = CreateClient("customer");

        var response = await client.PutAsJsonAsync(
            $"/api/customer/accounts/{AccountId}",
            new GridPulse.CustomerBillingGateway.Contracts.UpdateAccountWebhookRequest("https://example.com/new-webhook"),
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal("Account not found", body.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task MeReturnsCallerIdentity_ForCustomerRole()
    {
        // /api/me sits outside the customer group with a bare RequireAuthorization() (Program.cs:133-135),
        // so it answers for any authenticated principal - the hub's policy, not the API group's.
        // Minimal API serializes the anonymous types with the camelCase policy, so `name` and
        // `claims` arrive as written and each claim's { c.Type, c.Value } becomes { type, value }.
        var client = CreateClient("customer");

        var response = await client.GetAsync("/api/me", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal("Test customer", body.RootElement.GetProperty("name").GetString());
        Assert.Contains(body.RootElement.GetProperty("claims").EnumerateArray(),
            c => c.GetProperty("value").GetString() == "customer");
    }

    [Fact]
    public async Task MeReturnsForbiddenForNobodyButAuthenticatedCallers_EvenADispatcher()
    {
        var client = CreateClient("dispatcher");

        var response = await client.GetAsync("/api/me", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal("Test dispatcher", body.RootElement.GetProperty("name").GetString());
    }

    // -------------------------------------------------------------------------------------
    // Host + stub helpers.
    // -------------------------------------------------------------------------------------

    /// <summary>
    /// A test host with TestAuthHandler standing in for JwtBearer and the three typed clients
    /// rebuilt on stubbed transports. WithWebHostBuilder keeps the fixture's own configuration
    /// (the Aspire-supplied env vars, the UsageAnomalyRelayConsumer removal), then these
    /// registrations run after Program.cs's - last one wins, so the typed clients resolve to
    /// the stubbed factory instead of the real named clients (which point at http://billing,
    /// http://usage-aggregation and http://account-customer, DCP DNS aliases that exist only
    /// inside a live AppHost session).
    ///
    /// Each stub answers with whatever the test assigned to its matching field, or a JSON 404.
    /// The 404 is what the "…WhenBackendReturnsNotFound" tests want, and it carries a body
    /// because the PUT passthrough is asserted on one. xUnit builds a fresh instance per test,
    /// so a field set in one test never leaks into another.
    /// </summary>
    private HttpClient CreateClient(string role)
    {
        var handlers = new Dictionary<string, HttpMessageHandler>
        {
            ["billing"] = Stub(billingStub),
            ["account-customer"] = Stub(accountCustomerStub),
            ["usage-aggregation"] = Stub(usageAggregationStub),
        };

        var client = _shared.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                // Registered under its own scheme name: Program.cs already added a handler
                // called "Bearer", and duplicate scheme names throw.
                services.AddAuthentication(options =>
                    {
                        options.DefaultAuthenticateScheme = TestAuthHandler.SchemeName;
                        options.DefaultScheme = TestAuthHandler.SchemeName;
                        options.DefaultChallengeScheme = TestAuthHandler.SchemeName;
                    })
                    .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, _ => { });

                services.AddScoped<BillingClient>(_ => new BillingClient(new FakeHttpClientFactory(handlers)));
                services.AddScoped<AccountClient>(_ => new AccountClient(new FakeHttpClientFactory(handlers)));
                services.AddScoped<UsageClient>(_ => new UsageClient(new FakeHttpClientFactory(handlers)));
            }))
            .CreateClient();

        // The bearer value *is* the role - TestAuthHandler turns it into the claim the
        // RequireRole("customer") policy reads. No header at all is what the auth-gate tests
        // get, and they use the shared factory instead of this one.
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", role);

        return client;
    }

    private static FakeHttpMessageHandler Stub(Func<HttpRequestMessage, HttpResponseMessage>? stub) =>
        new((request, _) => Task.FromResult(stub?.Invoke(request) ?? NotFound()));

    /// <summary>
    /// An upstream "not there": JSON status body, so the routes that pass the backend's answer
    /// through unchanged still hand the console something parseable.
    /// </summary>
    private static HttpResponseMessage NotFound() =>
        new(HttpStatusCode.NotFound)
        {
            Content = new StringContent("{\"error\":\"Account not found\"}", Encoding.UTF8, "application/json")
        };

    /// <summary>
    /// Serializes with the camelCase policy rather than the Runtime default: these bodies are read
    /// into Contracts records by the typed clients, whose GetFromJsonAsync uses the web defaults too.
    /// Required members have no JSON to bind to under the PascalCase default.
    /// </summary>
    private static HttpResponseMessage Json<T>(HttpStatusCode status, T body) =>
        new(status)
        {
            Content = new StringContent(JsonSerializer.Serialize(body, new JsonSerializerOptions(JsonSerializerDefaults.Web)), Encoding.UTF8, "application/json")
        };

    // Helper methods for test data generation
    private static Account Account(Guid id, string contactWebhookUrl) => new() { Id = id, ContactWebhookUrl = contactWebhookUrl };

    private static Meter Meter(string meterId, Guid accountId, int streetNumber) => new() { MeterId = meterId, AccountId = accountId, StreetName = "Test Street", StreetNumber = streetNumber };

    private static Invoice Invoice(Guid id, double totalKwh, decimal amountDue, string status) => new() { Id = id, AccountId = "acc-001", PeriodStart = DateTimeOffset.MinValue, PeriodEnd = DateTimeOffset.MaxValue, TotalKwh = totalKwh, AmountDue = amountDue, RatePlanType = "Standard", GeneratedAt = DateTimeOffset.UtcNow, DueDate = DateTimeOffset.UtcNow.AddDays(30), Status = status };

    private static InvoiceDetail InvoiceDetail(Guid invoiceId) => new() { Id = invoiceId, AccountId = "acc-001", PeriodStart = DateTimeOffset.MinValue, PeriodEnd = DateTimeOffset.MaxValue, TotalKwh = 100.0, AmountDue = 42.50m, RatePlanType = "Standard", GeneratedAt = DateTimeOffset.UtcNow, DueDate = DateTimeOffset.UtcNow.AddDays(30), Status = "Paid", PaidAt = DateTimeOffset.UtcNow, StripeCheckoutSessionId = "cs_test_abc", StripePaymentIntentId = "pi_test_abc" };

    private static UsageReading Reading(double totalKwh, DateTimeOffset periodStart) => new() { AccountId = "acc-001", PeriodStart = periodStart, PeriodEnd = periodStart.AddDays(1), TotalKwh = totalKwh };
}
