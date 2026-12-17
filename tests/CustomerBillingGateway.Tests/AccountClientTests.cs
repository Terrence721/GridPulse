using System.Net;
using GridPulse.CustomerBillingGateway;
using GridPulse.CustomerBillingGateway.Contracts;

namespace GridPulse.CustomerBillingGateway.Tests;

/// <summary>
/// The "account-customer" named client's transport is stubbed rather than resolved from a
/// test host: the real one points at http://account-customer, which only resolves as a DCP
/// DNS alias inside a running AppHost session.
///
/// Note the paths have no /api prefix - AccountCustomer's route table (src/AccountCustomer/Program.cs)
/// maps "accounts" and "meters" directly, unlike Billing and UsageAggregation.
/// </summary>
public sealed class AccountClientTests
{
    [Fact]
    public async Task GetAccountsAsyncReturnsEveryAccount_WhenTheBackendReturnsData()
    {
        var first = Account();
        var second = Account();
        var (client, _) = Stubbed(_ => Json(HttpStatusCode.OK, new List<Account> { first, second }));

        var result = await client.GetAccountsAsync(TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.Equal(2, result.Count);
        Assert.Equal(first.Id, result[0].Id);
        Assert.Equal(second.Id, result[1].Id);
        Assert.Equal("https://example.com/webhook/first", result[0].ContactWebhookUrl);
    }

    [Fact]
    public async Task GetAccountsAsyncReturnsNull_WhenTheBackendReturns404()
    {
        var (client, _) = Stubbed(_ => new HttpResponseMessage(HttpStatusCode.NotFound));

        var result = await client.GetAccountsAsync(TestContext.Current.CancellationToken);

        Assert.Null(result);
    }

    [Fact]
    public async Task GetAccountAsyncReturnsTheAccount_WhenTheBackendReturnsIt()
    {
        var accountId = Guid.NewGuid();
        var (client, _) = Stubbed(_ => Json(HttpStatusCode.OK, Account(accountId)));

        var result = await client.GetAccountAsync(accountId, TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.Equal(accountId, result.Id);
        Assert.Equal("https://example.com/webhook/first", result.ContactWebhookUrl);
    }

    [Fact]
    public async Task GetAccountAsyncReturnsNull_WhenTheBackendReturns404()
    {
        var (client, _) = Stubbed(_ => new HttpResponseMessage(HttpStatusCode.NotFound));

        var result = await client.GetAccountAsync(Guid.NewGuid(), TestContext.Current.CancellationToken);

        Assert.Null(result);
    }

    [Fact]
    public async Task GetMetersAsyncReturnsEveryMeter_WhenTheBackendReturnsData()
    {
        var first = Meter("MTR-001", 100);
        var second = Meter("MTR-002", 200);
        var (client, _) = Stubbed(_ => Json(HttpStatusCode.OK, new List<Meter> { first, second }));

        var result = await client.GetMetersAsync(TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.Equal(2, result.Count);
        Assert.Equal("MTR-001", result[0].MeterId);
        Assert.Equal("MTR-002", result[1].MeterId);
        Assert.Equal(100, result[0].StreetNumber);
        Assert.Equal(200, result[1].StreetNumber);
    }

    [Fact]
    public async Task GetMetersAsyncReturnsNull_WhenTheBackendReturns404()
    {
        var (client, _) = Stubbed(_ => new HttpResponseMessage(HttpStatusCode.NotFound));

        var result = await client.GetMetersAsync(TestContext.Current.CancellationToken);

        Assert.Null(result);
    }

    [Fact]
    public async Task GetMeterAsyncReturnsTheMeter_WhenTheBackendReturnsIt()
    {
        var (client, _) = Stubbed(_ => Json(HttpStatusCode.OK, Meter("MTR-001", 100)));

        var result = await client.GetMeterAsync("MTR-001", TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.Equal("MTR-001", result.MeterId);
        Assert.Equal("Main St", result.StreetName);
    }

    [Fact]
    public async Task GetMeterAsyncReturnsNull_WhenTheBackendReturns404()
    {
        var (client, _) = Stubbed(_ => new HttpResponseMessage(HttpStatusCode.NotFound));

        var result = await client.GetMeterAsync("no-such-meter", TestContext.Current.CancellationToken);

        Assert.Null(result);
    }

    [Fact]
    public async Task UpdateAccountWebhookAsyncPassesTheResponseThroughUnchanged()
    {
        // The BFF copies this response's status, content type and body verbatim to the caller
        // (Program.cs:109-113), so the client must not map 404 to null or unwrap anything here.
        var accountId = Guid.NewGuid();
        var (client, _) = Stubbed(_ => new HttpResponseMessage(HttpStatusCode.NotFound)
        {
            Content = new StringContent("{\"error\":\"account not found\"}", Encoding.UTF8, "application/json")
        });

        var response = await client.UpdateAccountWebhookAsync(
            accountId, new UpdateAccountWebhookRequest("https://example.com/new-webhook"), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task UpdateAccountWebhookAsyncPutsTheWebhookRoute_WithTheRequestBody()
    {
        var accountId = Guid.NewGuid();
        var (client, sent) = Stubbed(_ => Json(HttpStatusCode.OK, Account(accountId)));

        var response = await client.UpdateAccountWebhookAsync(
            accountId, new UpdateAccountWebhookRequest("https://example.com/new-webhook"), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var posted = Assert.Single(sent);
        Assert.Equal("PUT", posted.Method);
        Assert.Equal($"/accounts/{accountId}", posted.Path);

        // Body content, so a contract change (a renamed property, a dropped field) is visible:
        // AccountCustomer binds this payload as its own update request.
        Assert.NotNull(posted.Body);
        using var body = JsonDocument.Parse(posted.Body);
        Assert.Equal("https://example.com/new-webhook", body.RootElement.GetProperty("contactWebhookUrl").GetString());
    }

    // Request shapes, because each path is AccountCustomer's own route table reached through the
    // "account-customer" named client (Program.cs:39-44, BaseAddress http://account-customer).
    [Theory]
    [InlineData("/accounts")]
    [InlineData("/meters")]
    public async Task GetCollectionsAsyncRequestGetAtTheBackendRoute(string expectedPath)
    {
        var (client, sent) = Stubbed(expectedPath == "/accounts"
            ? _ => Json(HttpStatusCode.OK, new List<Account>())
            : _ => Json(HttpStatusCode.OK, new List<Meter>()));

        if (expectedPath == "/accounts")
        {
            await client.GetAccountsAsync(TestContext.Current.CancellationToken);
        }
        else
        {
            await client.GetMetersAsync(TestContext.Current.CancellationToken);
        }

        var request = Assert.Single(sent);
        Assert.Equal("GET", request.Method);
        Assert.Equal(expectedPath, request.Path);
        Assert.Null(request.Body);
    }

    [Theory]
    [InlineData("account")]
    [InlineData("meter")]
    public async Task GetBySegmentAsyncRequestsGetAtTheItemRoute_WithTheIdAsTheSegment(string which)
    {
        var accountId = Guid.NewGuid();
        var meterId = "MTR-001";
        var (client, sent) = Stubbed(which == "account"
            ? _ => Json(HttpStatusCode.OK, Account(accountId))
            : _ => Json(HttpStatusCode.OK, Meter(meterId, 100)));

        if (which == "account")
        {
            await client.GetAccountAsync(accountId, TestContext.Current.CancellationToken);
        }
        else
        {
            await client.GetMeterAsync(meterId, TestContext.Current.CancellationToken);
        }

        var request = Assert.Single(sent);
        Assert.Equal("GET", request.Method);
        Assert.Equal(which == "account" ? $"/accounts/{accountId}" : $"/meters/{meterId}", request.Path);
    }

    private static Account Account(Guid? id = null) => new()
    {
        Id = id ?? Guid.NewGuid(),
        ContactWebhookUrl = "https://example.com/webhook/first"
    };

    private static Meter Meter(string meterId, int streetNumber) => new()
    {
        MeterId = meterId,
        AccountId = Guid.NewGuid(),
        StreetName = "Main St",
        StreetNumber = streetNumber
    };

    private static HttpResponseMessage Json<T>(HttpStatusCode status, T body) =>
        new(status)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
        };

    /// <summary>
    /// A client whose transport records what it was asked to send before answering, so a test can assert on
    /// the request the same way it asserts on the result. The body is read here (from the stub's side) while
    /// it is still readable. Account/Meter carry required members, so every stub body is a full object.
    /// </summary>
    private static (AccountClient Client, List<HttpRequestSnapshot> Sent) Stubbed(Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var sent = new List<HttpRequestSnapshot>();
        var factory = new FakeHttpClientFactory(new Dictionary<string, HttpMessageHandler>
        {
            ["account-customer"] = new FakeHttpMessageHandler(async (request, _) =>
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

        return (new AccountClient(factory), sent);
    }

    private sealed record HttpRequestSnapshot(string Method, string Path, string? Body);
}
