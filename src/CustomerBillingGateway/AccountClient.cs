using System.Net;
using System.Net.Http.Json;
using GridPulse.CustomerBillingGateway.Contracts;

namespace GridPulse.CustomerBillingGateway;

// Typed client for the AccountCustomer service's endpoints (src/AccountCustomer/Program.cs),
// which have no /api prefix. 404s map to null so the proxy endpoints pass "not found"
// straight through to the caller.
public sealed class AccountClient
{
    private readonly IHttpClientFactory _httpClientFactory;

    private HttpClient Client => _httpClientFactory.CreateClient("account-customer");

    public AccountClient(IHttpClientFactory httpClientFactory)
    {
        _httpClientFactory = httpClientFactory;
    }

    public async Task<List<Account>?> GetAccountsAsync(CancellationToken ct = default)
    {
        try
        {
            return await Client.GetFromJsonAsync<List<Account>>("accounts", ct);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // Pass the absence through as null.
            return null;
        }
    }

    public async Task<Account?> GetAccountAsync(Guid accountId, CancellationToken ct = default)
    {
        try
        {
            return await Client.GetFromJsonAsync<Account>($"accounts/{accountId}", ct);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // No such account - pass the absence through as null.
            return null;
        }
    }

    // PUT /accounts/{id} - the only account mutation in 4b scope: updating the contact
    // webhook URL customers see on their dashboard. Raw response back to the caller;
    // the endpoint copies its status/headers/body, the way the gateway proxies its
    // work-order mutations.
    public Task<HttpResponseMessage> UpdateAccountWebhookAsync(Guid accountId, UpdateAccountWebhookRequest request, CancellationToken ct = default)
    {
        return Client.PutAsJsonAsync($"accounts/{accountId}", request, ct);
    }

    public async Task<List<Meter>?> GetMetersAsync(CancellationToken ct = default)
    {
        try
        {
            return await Client.GetFromJsonAsync<List<Meter>>("meters", ct);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // Pass the absence through as null.
            return null;
        }
    }

    public async Task<Meter?> GetMeterAsync(string meterId, CancellationToken ct = default)
    {
        try
        {
            return await Client.GetFromJsonAsync<Meter>($"meters/{meterId}", ct);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // No such meter - pass the absence through as null.
            return null;
        }
    }
}
