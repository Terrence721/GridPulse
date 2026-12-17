using System.Globalization;
using System.Net;
using GridPulse.CustomerBillingGateway;
using GridPulse.CustomerBillingGateway.Contracts;
using Microsoft.AspNetCore.WebUtilities;

namespace GridPulse.CustomerBillingGateway.Tests;

/// <summary>
/// The "usage-aggregation" named client's transport is stubbed rather than resolved from a
/// test host: the real one points at http://usage-aggregation, which only resolves as a DCP
/// DNS alias inside a running AppHost session.
///
/// Unlike BillingClient and AccountClient, this one does not map 404 to null - an unknown
/// account surfaces as an HttpRequestException, which is what the console reports.
/// </summary>
public sealed class UsageClientTests
{
    [Fact]
    public async Task GetUsageSeriesAsyncReturnsEveryReading_WhenTheBackendReturnsData()
    {
        var readings = new List<UsageReading>
        {
            Reading("acc-001", 1, 412.0),
            Reading("acc-001", 2, 388.5),
            Reading("acc-001", 3, 640.25)
        };
        var (client, _) = Stubbed(_ => Json(HttpStatusCode.OK, readings));

        var result = await client.GetUsageSeriesAsync("acc-001", ct: TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.Equal(3, result.Count);
        Assert.Equal(412.0, result[0].TotalKwh);
        Assert.Equal(388.5, result[1].TotalKwh);
        Assert.Equal(640.25, result[2].TotalKwh);
    }

    [Fact]
    public async Task GetUsageSeriesAsyncReturnsEmptySeries_WhenTheBackendHasNoReadings()
    {
        // The kWh bar chart starts from an empty array, so this must not throw or return null.
        var (client, _) = Stubbed(_ => Json(HttpStatusCode.OK, new List<UsageReading>()));

        var result = await client.GetUsageSeriesAsync("acc-001", ct: TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.Empty(result);
    }

    [Fact]
    public async Task GetUsageSeriesAsyncSendsNoQuery_WhenNeitherWindowBoundIsGiven()
    {
        var (client, sent) = Stubbed(_ => Json(HttpStatusCode.OK, new List<UsageReading>()));

        await client.GetUsageSeriesAsync("acc-001", ct: TestContext.Current.CancellationToken);

        var request = Assert.Single(sent);
        Assert.Equal("GET", request.Method);
        Assert.Equal("/api/usage/acc-001", request.Path);
        Assert.Equal(string.Empty, request.Query);
    }

    [Fact]
    public async Task GetUsageSeriesAsyncSendsBothWindowBounds_WhenBothAreGiven()
    {
        var (client, sent) = Stubbed(_ => Json(HttpStatusCode.OK, new List<UsageReading>()));
        var from = new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero);
        var to = new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);

        await client.GetUsageSeriesAsync("acc-001", from, to, TestContext.Current.CancellationToken);

        var request = Assert.Single(sent);
        Assert.Equal("/api/usage/acc-001", request.Path);
        // Round-trip ("O") format on both keys, from first, so UsageAggregation's
        // DateTimeOffset? binding reads them back as the same instants it filters on.
        Assert.StartsWith("?from=", request.Query);
        Assert.Contains("&to=", request.Query);
        Assert.Equal(2, request.Query.Split('&', StringSplitOptions.RemoveEmptyEntries).Length);

        // Decoded the way the backend decodes it. QueryHelpers.ParseQuery is the parser
        // UsageAggregation's HttpRequest.Query uses, and like every query-string parser it reads
        // a bare "+" as a space - which would leave the offset unreadable and 500 the request.
        var parsed = QueryHelpers.ParseQuery(request.Query);
        Assert.Equal(from, DateTimeOffset.Parse(parsed["from"]!, CultureInfo.InvariantCulture));
        Assert.Equal(to, DateTimeOffset.Parse(parsed["to"]!, CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task GetUsageSeriesAsyncSendsOnlyTheBoundItWasGiven()
    {
        var fromOnly = new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero);
        var toOnly = new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);

        var (fromClient, fromSent) = Stubbed(_ => Json(HttpStatusCode.OK, new List<UsageReading>()));
        await fromClient.GetUsageSeriesAsync("acc-001", fromOnly, ct: TestContext.Current.CancellationToken);
        var fromQuery = Assert.Single(fromSent).Query;
        Assert.StartsWith("?from=", fromQuery);
        Assert.DoesNotContain("to=", fromQuery);

        var (toClient, toSent) = Stubbed(_ => Json(HttpStatusCode.OK, new List<UsageReading>()));
        await toClient.GetUsageSeriesAsync("acc-001", to: toOnly, ct: TestContext.Current.CancellationToken);
        var toQuery = Assert.Single(toSent).Query;
        Assert.StartsWith("?to=", toQuery);
        Assert.DoesNotContain("from=", toQuery);
    }

    [Fact]
    public async Task GetUsageSummaryAsyncReturnsTheAggregate_WhenTheBackendReturnsIt()
    {
        var summary = new UsageSummary { AccountId = "acc-001", ReadingCount = 12, TotalKwh = 4380.75 };
        var (client, _) = Stubbed(_ => Json(HttpStatusCode.OK, summary));

        var result = await client.GetUsageSummaryAsync("acc-001", TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.Equal(12, result.ReadingCount);
        Assert.Equal(4380.75, result.TotalKwh);
    }

    [Fact]
    public async Task GetUsageSeriesAsyncPropagatesFailure_WhenTheBackendReturns404()
    {
        // Deliberately different from the other two clients: no null mapping here, so the
        // console sees a failed request for an unknown account rather than an empty chart.
        var (client, _) = Stubbed(_ => new HttpResponseMessage(HttpStatusCode.NotFound));

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.GetUsageSeriesAsync("no-such-account", ct: TestContext.Current.CancellationToken));

        Assert.Equal(HttpStatusCode.NotFound, exception.StatusCode);
    }

    [Fact]
    public async Task GetUsageSummaryAsyncPropagatesFailure_WhenTheBackendIsUnavailable()
    {
        var (client, _) = Stubbed(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.GetUsageSummaryAsync("acc-001", TestContext.Current.CancellationToken));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, exception.StatusCode);
    }

    [Fact]
    public async Task GetUsageSummaryAsyncPropagatesTransportFailure_WhenTheBackendIsUnreachable()
    {
        var (client, _) = Stubbed(_ => throw new HttpRequestException("UsageAggregation is unreachable"));

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.GetUsageSummaryAsync("acc-001", TestContext.Current.CancellationToken));

        Assert.Null(exception.StatusCode);
    }

    // Request shapes, because each path is UsageAggregation's own route table reached through the
    // "usage-aggregation" named client (Program.cs:33-38 family, BaseAddress http://usage-aggregation).
    [Theory]
    [InlineData("/api/usage/acc-001", "series")]
    [InlineData("/api/usage/acc-001/summary", "summary")]
    public async Task GetUsageAsyncRequestsGetAtTheBackendRoute(string expectedPath, string which)
    {
        var (client, sent) = Stubbed(which == "series"
            ? _ => Json(HttpStatusCode.OK, new List<UsageReading>())
            : _ => Json(HttpStatusCode.OK, new UsageSummary { AccountId = "acc-001", ReadingCount = 0, TotalKwh = 0 }));

        if (which == "series")
        {
            await client.GetUsageSeriesAsync("acc-001", ct: TestContext.Current.CancellationToken);
        }
        else
        {
            await client.GetUsageSummaryAsync("acc-001", TestContext.Current.CancellationToken);
        }

        var request = Assert.Single(sent);
        Assert.Equal("GET", request.Method);
        // "summary" is a sibling of the account segment, not a query key: /api/usage/{accountId}/summary.
        Assert.Equal(expectedPath, request.Path);
        Assert.Null(request.Body);
    }

    private static UsageReading Reading(string accountId, int month, double totalKwh) => new()
    {
        AccountId = accountId,
        PeriodStart = new DateTimeOffset(2026, month, 1, 0, 0, 0, TimeSpan.Zero),
        PeriodEnd = new DateTimeOffset(2026, month, 28, 0, 0, 0, TimeSpan.Zero),
        TotalKwh = totalKwh
    };

    private static HttpResponseMessage Json<T>(HttpStatusCode status, T body) =>
        new(status)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
        };

    /// <summary>
    /// A client whose transport records what it was asked to send before answering, so the query string
    /// the client composes is assertable, not just the path. The body is read here (from the stub's side)
    /// while it is still readable. UsageReading/UsageSummary carry required members, so every stub body
    /// is a full object.
    /// </summary>
    private static (UsageClient Client, List<HttpRequestSnapshot> Sent) Stubbed(Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var sent = new List<HttpRequestSnapshot>();
        var factory = new FakeHttpClientFactory(new Dictionary<string, HttpMessageHandler>
        {
            ["usage-aggregation"] = new FakeHttpMessageHandler(async (request, _) =>
            {
                sent.Add(new HttpRequestSnapshot(
                    request.Method.Method,
                    request.RequestUri!.AbsolutePath,
                    request.RequestUri.Query,
                    request.Content is null
                        ? null
                        : await request.Content.ReadAsStringAsync(cancellationToken)));

                return respond(request);
            })
        });

        return (new UsageClient(factory), sent);
    }

    private sealed record HttpRequestSnapshot(string Method, string Path, string Query, string? Body);
}
