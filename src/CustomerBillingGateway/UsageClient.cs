using System.Net.Http.Json;
using GridPulse.CustomerBillingGateway.Contracts;

namespace GridPulse.CustomerBillingGateway;

// Typed client for the UsageAggregation service's JSON usage-series endpoints
// (src/UsageAggregation/Program.cs), same shape as GridOperationsGateway's GridOperationsClient.
public sealed class UsageClient
{
    private readonly IHttpClientFactory _httpClientFactory;

    private HttpClient Client => _httpClientFactory.CreateClient("usage-aggregation");

    public UsageClient(IHttpClientFactory httpClientFactory)
    {
        _httpClientFactory = httpClientFactory;
    }

    // GET /api/usage/{accountId}?from=...&to=... - the kWh series for the charts. Both
    // query keys are optional; when omitted the window is unbounded.
    public async Task<List<UsageReading>> GetUsageSeriesAsync(
        string accountId,
        DateTimeOffset? from = null,
        DateTimeOffset? to = null,
        CancellationToken ct = default)
    {
        var query = new List<string>();
        // Escaped, not interpolated raw: a query-string parser reads a bare "+" as a space, so
        // the "O" format's "+00:00" would reach UsageAggregation as " 00:00" and its
        // DateTimeOffset.Parse would throw. EscapeDataString turns it into "%2B00%3A00".
        if (from is not null) { query.Add($"from={Uri.EscapeDataString(from.Value.ToString("O"))}"); }
        if (to is not null) { query.Add($"to={Uri.EscapeDataString(to.Value.ToString("O"))}"); }
        var suffix = query.Count > 0 ? "?" + string.Join("&", query) : string.Empty;
        // The endpoint always returns an array for a known account; the Json
        // deserializer's nullable return is a false alarm here.
        return (await Client.GetFromJsonAsync<List<UsageReading>>($"api/usage/{accountId}{suffix}", ct))!;
    }

    // GET /api/usage/{accountId}/summary - reading count + lifetime kWh total.
    public async Task<UsageSummary> GetUsageSummaryAsync(string accountId, CancellationToken ct = default)
    {
        return (await Client.GetFromJsonAsync<UsageSummary>($"api/usage/{accountId}/summary", ct))!;
    }
}
