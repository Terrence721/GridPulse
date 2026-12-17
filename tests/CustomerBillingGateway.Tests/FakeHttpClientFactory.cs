using Microsoft.Extensions.Http;

namespace GridPulse.CustomerBillingGateway.Tests;

internal sealed class FakeHttpClientFactory(Dictionary<string, HttpMessageHandler> handlers) : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new(handlers.GetValueOrDefault(name) ?? throw new InvalidOperationException($"No handler registered for client '{name}'"), disposeHandler: false)
    {
        BaseAddress = new Uri("https://localhost/")
    };
}
