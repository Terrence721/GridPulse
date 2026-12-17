using System.Net;
using GridPulse.CustomerBillingGateway;
using GridPulse.CustomerBillingGateway.Contracts;

namespace GridPulse.CustomerBillingGateway.Tests;

/// <summary>
/// The "billing" named client's transport is stubbed here rather than resolved from a
/// test host: the real one points at http://billing, which only exists as a DCP DNS alias
/// inside a running AppHost session. A stub answers the exact paths the client asks for,
/// so both the response mapping and the request shape are covered without a cluster.
/// </summary>
public sealed class BillingClientTests
{
    [Fact]
    public async Task GetInvoicesAsyncReturnsEveryInvoice_WhenBillingReturnsData()
    {
        var first = Invoice(Guid.NewGuid(), "acc-001", 812.5, 96.40m, "Open");
        var second = Invoice(Guid.NewGuid(), "acc-001", 640.0, 74.15m, "Paid");
        var (client, _) = Stubbed(_ => Json(HttpStatusCode.OK, new List<Invoice> { first, second }));

        var result = await client.GetInvoicesAsync("acc-001", TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.Equal(2, result.Count);
        Assert.Equal(first.Id, result[0].Id);
        Assert.Equal(second.Id, result[1].Id);
        Assert.Equal(812.5, result[0].TotalKwh);
        Assert.Equal(96.40m, result[0].AmountDue);
        Assert.Equal("Open", result[0].Status);
        Assert.Equal("Paid", result[1].Status);
    }

    [Fact]
    public async Task GetInvoicesAsyncReturnsEmptyList_WhenBillingHasNoInvoicesForTheAccount()
    {
        var (client, _) = Stubbed(_ => Json(HttpStatusCode.OK, new List<Invoice>()));

        var result = await client.GetInvoicesAsync("acc-001", TestContext.Current.CancellationToken);

        // An account with no history is an empty array from Billing, not a 404, so it
        // must reach the console as an empty list rather than null.
        Assert.NotNull(result);
        Assert.Empty(result);
    }

    [Fact]
    public async Task GetInvoicesAsyncReturnsNull_WhenBillingReturns404()
    {
        var (client, _) = Stubbed(_ => new HttpResponseMessage(HttpStatusCode.NotFound));

        var result = await client.GetInvoicesAsync("no-such-account", TestContext.Current.CancellationToken);

        Assert.Null(result);
    }

    [Fact]
    public async Task GetInvoiceAsyncReturnsTheStripeFields_WhenBillingReturnsTheDetail()
    {
        var invoiceId = Guid.NewGuid();
        var detail = new InvoiceDetail
        {
            Id = invoiceId,
            AccountId = "acc-001",
            PeriodStart = new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero),
            PeriodEnd = new DateTimeOffset(2026, 2, 28, 0, 0, 0, TimeSpan.Zero),
            TotalKwh = 640.0,
            AmountDue = 74.15m,
            RatePlanType = "ResidentialFlat",
            GeneratedAt = new DateTimeOffset(2026, 3, 1, 6, 0, 0, TimeSpan.Zero),
            DueDate = new DateTimeOffset(2026, 3, 15, 6, 0, 0, TimeSpan.Zero),
            Status = "Paid",
            PaidAt = new DateTimeOffset(2026, 3, 10, 14, 22, 0, TimeSpan.Zero),
            StripeCheckoutSessionId = "cs_test_abc",
            StripePaymentIntentId = "pi_test_123"
        };
        var (client, _) = Stubbed(_ => Json(HttpStatusCode.OK, detail));

        var result = await client.GetInvoiceAsync("acc-001", invoiceId, TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.Equal(invoiceId, result.Id);
        Assert.Equal("cs_test_abc", result.StripeCheckoutSessionId);
        Assert.Equal("pi_test_123", result.StripePaymentIntentId);
        Assert.Equal(detail.PaidAt, result.PaidAt);
    }

    [Fact]
    public async Task GetInvoiceAsyncReturnsNull_WhenBillingReturns404()
    {
        var (client, _) = Stubbed(_ => new HttpResponseMessage(HttpStatusCode.NotFound));

        var result = await client.GetInvoiceAsync("acc-001", Guid.NewGuid(), TestContext.Current.CancellationToken);

        Assert.Null(result);
    }

    [Fact]
    public async Task GetInvoicesAsyncPropagatesFailure_WhenBillingIsUnavailable()
    {
        // Only 404 is mapped to null. A 503 has to travel as an exception so the console
        // shows "billing is down" instead of an empty history.
        var (client, _) = Stubbed(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.GetInvoicesAsync("acc-001", TestContext.Current.CancellationToken));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, exception.StatusCode);
    }

    [Fact]
    public async Task GetInvoicesAsyncPropagatesTransportFailure_WhenBillingIsUnreachable()
    {
        var (client, _) = Stubbed(_ => throw new HttpRequestException("Billing is unreachable"));

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.GetInvoicesAsync("acc-001", TestContext.Current.CancellationToken));

        Assert.Null(exception.StatusCode);
    }

    // Request shapes, because each path is Billing's own route table reached through the
    // "billing" named client (Program.cs:33-38, BaseAddress http://billing). A path that
    // drifts here fails against a live backend rather than in a test.
    [Theory]
    [InlineData("acc-001", "/api/invoices/acc-001")]
    [InlineData("A-1234", "/api/invoices/A-1234")]
    public async Task GetInvoicesAsyncRequestsGetAtTheBillingCollectionRoute(string accountId, string expectedPath)
    {
        var (client, sent) = Stubbed(_ => Json(HttpStatusCode.OK, new List<Invoice>()));

        await client.GetInvoicesAsync(accountId, TestContext.Current.CancellationToken);

        var request = Assert.Single(sent);
        Assert.Equal("GET", request.Method);
        Assert.Equal(expectedPath, request.Path);
        Assert.Null(request.Body);
    }

    [Fact]
    public async Task GetInvoiceAsyncRequestsGetAtTheItemRoute_WithTheGuidAsTheSegment()
    {
        var invoiceId = Guid.NewGuid();
        var (client, sent) = Stubbed(_ => Json(HttpStatusCode.OK, InvoiceDetail(invoiceId, "acc-001")));

        await client.GetInvoiceAsync("acc-001", invoiceId, TestContext.Current.CancellationToken);

        var request = Assert.Single(sent);
        Assert.Equal("GET", request.Method);
        // The exact path: the route is /api/invoices/{accountId}/{id}, so a dropped or
        // appended segment here would be a different endpoint.
        Assert.Equal($"/api/invoices/acc-001/{invoiceId}", request.Path);
    }

    private static Invoice Invoice(Guid id, string accountId, double totalKwh, decimal amountDue, string status) => new()
    {
        Id = id,
        AccountId = accountId,
        PeriodStart = new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero),
        PeriodEnd = new DateTimeOffset(2026, 2, 28, 0, 0, 0, TimeSpan.Zero),
        TotalKwh = totalKwh,
        AmountDue = amountDue,
        RatePlanType = "ResidentialFlat",
        GeneratedAt = new DateTimeOffset(2026, 3, 1, 6, 0, 0, TimeSpan.Zero),
        DueDate = new DateTimeOffset(2026, 3, 15, 6, 0, 0, TimeSpan.Zero),
        Status = status
    };

    private static InvoiceDetail InvoiceDetail(Guid id, string accountId) => new()
    {
        Id = id,
        AccountId = accountId,
        PeriodStart = new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero),
        PeriodEnd = new DateTimeOffset(2026, 2, 28, 0, 0, 0, TimeSpan.Zero),
        TotalKwh = 640.0,
        AmountDue = 74.15m,
        RatePlanType = "ResidentialFlat",
        GeneratedAt = new DateTimeOffset(2026, 3, 1, 6, 0, 0, TimeSpan.Zero),
        DueDate = new DateTimeOffset(2026, 3, 15, 6, 0, 0, TimeSpan.Zero),
        Status = "Paid",
        PaidAt = new DateTimeOffset(2026, 3, 10, 14, 22, 0, TimeSpan.Zero),
        StripeCheckoutSessionId = "cs_test_abc",
        StripePaymentIntentId = "pi_test_123"
    };

    private static HttpResponseMessage Json<T>(HttpStatusCode status, T body) =>
        new(status)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
        };

    /// <summary>
    /// A client whose transport records what it was asked to send before answering, so a test can assert on
    /// the request the same way it asserts on the result. The body is read here (from the stub's side) while
    /// it is still readable. Invoice/InvoiceDetail carry required members, so every stub body is a full object.
    /// </summary>
    private static (BillingClient Client, List<HttpRequestSnapshot> Sent) Stubbed(Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var sent = new List<HttpRequestSnapshot>();
        var factory = new FakeHttpClientFactory(new Dictionary<string, HttpMessageHandler>
        {
            ["billing"] = new FakeHttpMessageHandler(async (request, _) =>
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

        return (new BillingClient(factory), sent);
    }

    private sealed record HttpRequestSnapshot(string Method, string Path, string? Body);
}
