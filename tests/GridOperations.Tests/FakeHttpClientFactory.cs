using Microsoft.Extensions.Http;

namespace GridPulse.GridOperations.Tests;

/// <summary>
/// Hands back a HttpClient wired to the handler registered under the requested name, with a base
/// address set because UsageAnomalyConsumer builds a relative request path. An unregistered name
/// throws rather than silently returning a client that would try the real network.
/// Copied from GridOperationsGateway.Tests, where the same class is internal to that assembly.
/// </summary>
internal sealed class FakeHttpClientFactory(Dictionary<string, HttpMessageHandler> handlers) : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new(handlers.GetValueOrDefault(name) ?? throw new InvalidOperationException($"No handler registered for client '{name}'"), disposeHandler: false)
    {
        BaseAddress = new Uri("https://localhost/")
    };
}
