using System.Net;
using System.Net.Http.Json;
using GridPulse.CustomerBillingGateway.Contracts;

namespace GridPulse.CustomerBillingGateway;

// Typed client for the Billing service's invoice endpoints (src/Billing/Program.cs),
// same shape as GridOperationsGateway's GridOperationsClient. 404s map to null so
// the proxy endpoints can pass "not found" straight through to the caller.
public sealed class BillingClient
{
    private readonly IHttpClientFactory _httpClientFactory;

    private HttpClient Client => _httpClientFactory.CreateClient("billing");

    public BillingClient(IHttpClientFactory httpClientFactory)
    {
        _httpClientFactory = httpClientFactory;
    }

    public async Task<List<Invoice>?> GetInvoicesAsync(string accountId, CancellationToken ct = default)
    {
        try
        {
            return await Client.GetFromJsonAsync<List<Invoice>>($"api/invoices/{accountId}", ct);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // No invoice for this account yet - pass the absence through as null.
            return null;
        }
    }

    public async Task<InvoiceDetail?> GetInvoiceAsync(string accountId, Guid invoiceId, CancellationToken ct = default)
    {
        try
        {
            return await Client.GetFromJsonAsync<InvoiceDetail>($"api/invoices/{accountId}/{invoiceId}", ct);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // No invoice for this id - pass the absence through as null.
            return null;
        }
    }
}
